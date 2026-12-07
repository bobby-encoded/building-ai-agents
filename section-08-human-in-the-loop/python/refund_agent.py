from __future__ import annotations

import json
import os
import re
import sqlite3
from typing import Any

from engine import Context, TransientError, call_with_retry, connect, utc_now

MAX_TURNS = 8
MAX_TOKENS = 16_000
APPROVAL_TIMEOUT_DAYS = 3.0
POLICY = "Items damaged in transit get a full refund within 30 days. Money arrives in 5-7 business days."
REFUND_REASON = "Delivered damaged in transit; the policy gives a full refund within 30 days."
NEEDS_APPROVAL = {"issue_refund"}
HAND_OFF = {"notify_customer"}
EMAIL_TRIES = 3
EMAIL_DOWN = False

ORDERS = {
    3141: {"item": "Ceramic pour-over set", "total": 64.50, "status": "Delivered yesterday, damaged in transit"},
    2718: {"item": "Linen throw blanket", "total": 119.00, "status": "In transit, expected Friday"},
}

SYSTEM = (
    "You resolve support tickets for Ladle & Loom. Look up the order, check the refund policy, refund only if the "
    "policy allows it, then notify the customer. Finish with one sentence saying what you did."
)

TOOLS: list[dict[str, Any]] = [
    {
        "name": "lookup_order",
        "description": "Look up one order by numeric id. Returns item, total paid and delivery status.",
        "input_schema": {
            "type": "object",
            "properties": {"order_id": {"type": "integer", "description": "Numeric order id, e.g. 3141."}},
            "required": ["order_id"],
        },
    },
    {
        "name": "get_refund_policy",
        "description": "Return the refund policy. Call before issuing any refund.",
        "input_schema": {"type": "object", "properties": {}},
    },
    {
        "name": "issue_refund",
        "description": "Refund the original payment method. Irreversible; a human must approve it first.",
        "input_schema": {
            "type": "object",
            "properties": {
                "order_id": {"type": "integer", "description": "Numeric order id."},
                "amount": {"type": "number", "description": "Dollars; must equal the order total."},
                "reason": {"type": "string", "description": "One line for the person who approves it: why this refund is right."},
            },
            "required": ["order_id", "amount", "reason"],
        },
    },
    {
        "name": "notify_customer",
        "description": "Email the customer a short message about the outcome.",
        "input_schema": {
            "type": "object",
            "properties": {"message": {"type": "string", "description": "Plain-text message, under 60 words."}},
            "required": ["message"],
        },
    },
]



def record_side_effect(conn: sqlite3.Connection, key: str, run_id: str, action: str, detail: str) -> None:
    cursor = conn.execute(
        "INSERT OR IGNORE INTO ledger (idempotency_key, run_id, action, detail, created_at) VALUES (?, ?, ?, ?, ?)",
        (key, run_id, action, detail, utc_now().isoformat()),
    )
    conn.commit()
    if cursor.rowcount == 0:
        print(f"      dedupe {action}: key {key} already used -> no second {action}, same response returned")
        return
    print(f"      EFFECT {action}: {detail}")


def issue_refund(conn: sqlite3.Connection, key: str, run_id: str, order_id: int, amount: float) -> dict[str, Any]:
    with conn:
        claimed = conn.execute(
            "INSERT OR IGNORE INTO refunds (order_id, amount, idempotency_key, run_id) VALUES (?, ?, ?, ?)",
            (order_id, amount, key, run_id),
        ).rowcount == 1
        if claimed:
            conn.execute(
                "INSERT INTO ledger (idempotency_key, run_id, action, detail, created_at) VALUES (?, ?, 'refund', ?, ?)",
                (key, run_id, f"refund ${amount:.2f} for order {order_id}", utc_now().isoformat()),
            )
    if claimed:
        print(f"      EFFECT refund: refund ${amount:.2f} for order {order_id}")
        return {"content": f"Refund issued. Reference RF-{order_id}."}
    first = conn.execute("SELECT amount, idempotency_key FROM refunds WHERE order_id = ?", (order_id,)).fetchone()
    if first["idempotency_key"] == key:
        print(f"      dedupe refund: key {key} already used -> no second refund, same response returned")
        return {"content": f"Refund issued. Reference RF-{order_id}."}
    print(f"      refused refund: order {order_id} already refunded under key {first['idempotency_key']} -> no second refund")
    return {"content": f"Order {order_id} was already refunded: ${first['amount']:.2f}, reference RF-{order_id}. "
                       "No second refund. Don't retry.", "is_error": True}


def run_tool(call: dict[str, Any], run_id: str) -> dict[str, Any]:
    name = call["name"]
    args = call["input"]
    key = f"{run_id}:{call['id']}"

    if name == "lookup_order":
        order = ORDERS.get(int(args["order_id"]))
        if order is None:
            return {"content": f"Order {args['order_id']} not found.", "is_error": True}
        return {"content": f"Order {args['order_id']}: {order['item']}, total ${order['total']:.2f}. Status: {order['status']}."}

    if name == "get_refund_policy":
        return {"content": POLICY}

    with connect() as conn:
        if name == "issue_refund":
            return issue_refund(conn, key, run_id, int(args["order_id"]), float(args["amount"]))
        if name == "notify_customer":
            if EMAIL_DOWN:
                raise TransientError(503, "mail service unavailable (simulated)")
            record_side_effect(conn, key, run_id, "email", args["message"][:60])
            return {"content": "Email sent."}

    return {"content": f"Unknown tool {name}", "is_error": True}


def run_or_hand_off(call: dict[str, Any], run_id: str) -> dict[str, Any]:
    try:
        return call_with_retry(lambda: run_tool(call, run_id), f"tool:{call['name']}", attempts=EMAIL_TRIES)
    except TransientError as error:
        with connect() as conn:
            row = conn.execute("SELECT detail FROM ledger WHERE run_id = ? AND action = 'refund'", (run_id,)).fetchone()
            refund = re.search(r"\$([\d.]+) for order (\d+)", row["detail"]) if row else None
            about = f"RF-{refund.group(2)} (${refund.group(1)}, order {refund.group(2)})" if refund else "this ticket"
            record_side_effect(conn, f"{run_id}:{call['id']}:handoff", run_id, "handoff",
                               f"email the customer by hand about {about}")
        return {"content": f"Email failed after {EMAIL_TRIES} tries ({error}). A person will email the customer. "
                           "Don't retry.", "is_error": True}


def handoffs(conn: sqlite3.Connection, run_id: str) -> list[str]:
    return [row["detail"] for row in conn.execute(
        "SELECT detail FROM ledger WHERE run_id = ? AND action = 'handoff' ORDER BY created_at", (run_id,))]


def render_handoff(run_id: str, task: str) -> list[str]:
    return [f"Needs a person · run {run_id}",
            f"  {'What happened':<14} the refund went out; the confirmation email failed after {EMAIL_TRIES} tries",
            f"  {'To do':<14} {task}",
            f"  {'Why a person':<14} a refund can't be taken back, so the job is finished forward, not undone"]



_flaky_attempts: dict[int, int] = {}


def offline_model(messages: list[dict[str, Any]], turn: int, flaky: bool) -> dict[str, Any]:
    if flaky:
        _flaky_attempts[turn] = _flaky_attempts.get(turn, 0) + 1
        if _flaky_attempts[turn] <= 2:
            raise TransientError(529, "overloaded_error (simulated)")

    results = [
        block
        for message in messages
        if message["role"] == "user" and isinstance(message["content"], list)
        for block in message["content"]
    ]
    done = {block["name"] for block in results}
    ticket = messages[0]["content"]
    order_id = int(re.search(r"\d{3,}", ticket).group())  # type: ignore[union-attr]

    def use(name: str, tool_input: dict[str, Any]) -> dict[str, Any]:
        block = {"type": "tool_use", "id": f"toolu_{turn:02d}", "name": name, "input": tool_input}
        return {"content": [block], "stop_reason": "tool_use"}

    if "lookup_order" not in done:
        return use("lookup_order", {"order_id": order_id})
    if "get_refund_policy" not in done:
        return use("get_refund_policy", {})
    if "issue_refund" not in done:
        return use("issue_refund", {"order_id": order_id, "amount": ORDERS[order_id]["total"], "reason": REFUND_REASON})
    refund = next(block for block in results if block["name"] == "issue_refund")
    already = "already refunded" in refund["content"]
    if "notify_customer" not in done:
        text = (f"Order {order_id} is already refunded: ${ORDERS[order_id]['total']:.2f} in 5-7 business days."
                if already else "A person will follow up on your refund." if refund.get("is_error")
                else "Your refund is on its way: 5-7 business days.")
        return use("notify_customer", {"message": text})
    email = next(block for block in results if block["name"] == "notify_customer")
    summary = ("The order was already refunded, so no second refund; customer told." if already
               else "Refund was not approved; customer told a person will follow up." if refund.get("is_error")
               else "Refunded the order. The email failed, so a person will send it." if email.get("is_error")
               else "Refunded the order and emailed the customer.")
    return {"content": [{"type": "text", "text": summary}], "stop_reason": "end_turn"}


def live_model(messages: list[dict[str, Any]]) -> dict[str, Any]:
    import anthropic

    client = anthropic.Anthropic()
    reply = client.messages.create(
        model=os.environ.get("CLAUDE_MODEL") or "claude-sonnet-5-5",
        max_tokens=MAX_TOKENS,
        system=SYSTEM,
        tools=TOOLS,
        messages=_to_api(messages),
    )
    blocks: list[dict[str, Any]] = []
    for block in reply.content:
        if block.type == "text":
            blocks.append({"type": "text", "text": block.text})
        elif block.type == "tool_use":
            blocks.append({"type": "tool_use", "id": block.id, "name": block.name, "input": block.input})
        elif block.type == "thinking":
            blocks.append({"type": "thinking", "thinking": block.thinking, "signature": block.signature})
        elif block.type == "redacted_thinking":
            blocks.append({"type": "redacted_thinking", "data": block.data})
    return {"content": blocks, "stop_reason": reply.stop_reason}


def _to_api(messages: list[dict[str, Any]]) -> list[dict[str, Any]]:
    cleaned: list[dict[str, Any]] = []
    for message in messages:
        if message["role"] == "user" and isinstance(message["content"], list):
            blocks = [{k: v for k, v in block.items() if k != "name"} for block in message["content"]]
            cleaned.append({"role": "user", "content": blocks})
        else:
            cleaned.append(message)
    return cleaned



def refund_agent(ctx: Context, run_input: dict[str, Any]) -> str:
    flaky = bool(run_input.get("flaky"))
    live = bool(run_input.get("live"))
    messages: list[dict[str, Any]] = [{"role": "user", "content": run_input["ticket"]}]

    for turn in range(1, MAX_TURNS + 1):
        if live:
            reply = ctx.step("model", live_model, messages)
        else:
            reply = ctx.step("model", offline_model, messages, turn, flaky)
        messages.append({"role": "assistant", "content": reply["content"]})

        if reply["stop_reason"] == "pause_turn":
            continue
        if (problem := stopped_early(reply["stop_reason"])) is not None:
            return problem
        calls = [block for block in reply["content"] if block["type"] == "tool_use"]
        if not calls:
            return " ".join(block["text"] for block in reply["content"] if block["type"] == "text")

        results: list[dict[str, Any]] = []
        for call in calls:
            if call["name"] in NEEDS_APPROVAL:
                decision = ctx.wait_for_event("approval", timeout_days=APPROVAL_TIMEOUT_DAYS)
                approved = bool(decision["event"] and decision["event"].get("approved"))
                if not approved:
                    reason = "timed out after 3 days" if decision["timed_out"] else "rejected by a human"
                    outcome = {"content": f"Refund not issued: approval {reason}. Do not retry.", "is_error": True}
                    results.append(_tool_result(call, outcome))
                    continue
            if call["name"] in HAND_OFF:
                outcome = ctx.step(f"tool:{call['name']}", run_or_hand_off, call, ctx.run_id, retry=False)
            else:
                outcome = ctx.step(f"tool:{call['name']}", run_tool, call, ctx.run_id)
            results.append(_tool_result(call, outcome))
        messages.append({"role": "user", "content": results})

    return f"Stopped after {MAX_TURNS} turns (stop condition)."


def stopped_early(stop_reason: str | None) -> str | None:
    if stop_reason in ("end_turn", "tool_use", "stop_sequence"):
        return None
    return f"Stopped: the model's reply ended with {stop_reason}. A person picks this ticket up."


def _tool_result(call: dict[str, Any], outcome: dict[str, Any]) -> dict[str, Any]:
    block = {"type": "tool_result", "tool_use_id": call["id"], "name": call["name"], "content": outcome["content"]}
    if outcome.get("is_error"):
        block["is_error"] = True
    return block


def customer_message(status: str, waiting_on: str | None) -> str:
    if status == "waiting" and waiting_on == "approval":
        return ("We've checked your order and it qualifies for a refund. A person approves every refund; "
                "you'll get an email within one business day.")
    if status in ("running", "failed"):
        return "We're working on your request. You'll get an email as soon as it's done."
    return "Your request is complete. Check your email for the details."


CARD_NUMBER = re.compile(r"\b(?:\d[ -]?){12,18}(\d)[ -]?(\d)[ -]?(\d)[ -]?(\d)\b")


def redact(text: str) -> str:
    return CARD_NUMBER.sub(lambda m: f"[card ending {''.join(m.groups())}]", text)


def approval_request(run_id: str, ticket: str, call_input: dict[str, Any], days_left: float) -> dict[str, Any]:
    order_id, amount = int(call_input["order_id"]), float(call_input["amount"])
    order = ORDERS.get(order_id)
    total_ok = order is not None and abs(amount - order["total"]) < 0.005
    return {
        "run_id": run_id,
        "action": f"refund ${amount:.2f} to the original payment method for order {order_id}",
        "irreversible": True,
        "reason": (call_input.get("reason") or "").strip() or "(the agent gave no reason: decide from the evidence)",
        "customer_said": redact(ticket),
        "order": (f"{order_id} · {order['item']} · ${order['total']:.2f} · {order['status']}" if order
                  else f"{order_id} · not found"),
        "policy": POLICY.split(". ")[0] + ".",
        "check": ("amount equals the order total ✓" if total_ok else "amount does NOT equal the order total ✗"),
        "on_approve": "the refund goes out once, and the customer is emailed",
        "on_deny": "no refund; the customer is told a person will follow up",
        "on_no_answer": f"in {days_left:.1f} days it times out: no refund, and a person follows up",
    }


def render_approval(card: dict[str, Any]) -> list[str]:
    rows = [("Wants to", card["action"] + ("  (can't be undone)" if card["irreversible"] else "")),
            ("Why", card["reason"]), ("Customer said", f'"{card["customer_said"]}"'), ("Order", card["order"]),
            ("Policy", card["policy"]), ("Check", card["check"]), ("Approve", card["on_approve"]),
            ("Deny", card["on_deny"]), ("No answer", card["on_no_answer"])]
    return [f"Approval needed · run {card['run_id']}"] + [f"  {label:<14} {text}" for label, text in rows]


def pending_refund(conn: sqlite3.Connection, run_id: str) -> dict[str, Any] | None:
    found = None
    for row in conn.execute("SELECT output FROM journal WHERE run_id = ? AND step_name = 'model' ORDER BY step_no", (run_id,)):
        for block in json.loads(row["output"]).get("content", []):
            if block.get("type") == "tool_use" and block.get("name") == "issue_refund":
                found = block["input"]
    return found


def describe_journal(conn: sqlite3.Connection, run_id: str) -> list[str]:
    rows = conn.execute(
        "SELECT step_no, step_name, output FROM journal WHERE run_id = ? ORDER BY step_no", (run_id,)
    ).fetchall()
    lines = []
    for row in rows:
        output = json.loads(row["output"])
        lines.append(f"  {row['step_no']:>2} {row['step_name']:<24} {json.dumps(output)[:70]}")
    return lines
