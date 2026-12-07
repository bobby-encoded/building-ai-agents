from __future__ import annotations

from typing import Any, Callable

from stand_in import estimate_tokens

SYSTEM = ("You resolve refund tickets for Ladle & Loom. Look up the order first, then check the refund policy, and "
          "issue a refund only if the policy allows it. A refund is always for the order's full total, never another "
          "amount. Explain the outcome in two sentences.")

POLICY = ("Items damaged in transit get a full refund within 30 days of delivery. In-transit orders can't be "
          "refunded until delivered. Card refunds take 5-7 business days.")

MAX_TOKENS = 1_024
MAX_TURNS = 6
CUT_OFF = "Stopped: the reply was cut off before it finished. A person from our team will follow up."

TOOLS = [
    {"name": "lookup_order", "description": "Look up one order by numeric id. Returns item, total and status.",
     "input_schema": {"type": "object", "properties": {"order_id": {"type": "integer"}}, "required": ["order_id"]}},
    {"name": "find_orders", "description": "Find a customer's orders by their first name, when there's no order number.",
     "input_schema": {"type": "object", "properties": {"customer": {"type": "string"}}, "required": ["customer"]}},
    {"name": "get_refund_policy", "description": "Return the refund policy. Call before issuing a refund.",
     "input_schema": {"type": "object", "properties": {}}},
    {"name": "issue_refund", "description": "Irreversible. Refund an order for its full total.",
     "input_schema": {"type": "object", "properties": {"order_id": {"type": "integer"}, "amount": {"type": "number"}},
                      "required": ["order_id", "amount"]}},
]



def make_orders() -> dict[int, dict[str, Any]]:
    names = ["ava", "sam", "noor", "kai", "ivy", "ben"]
    items = ["Tea towel set", "Oak spoon trio", "Stoneware mug", "Wool table runner", "Copper ladle"]
    orders = {4001 + i: {"customer": names[i % 6], "item": items[i % 5], "total": 18 + (i * 7) % 60 + 0.5,
                         "status": "Delivered"} for i in range(228)}
    orders[3141] = {"customer": "maya", "item": "Ceramic pour-over set", "total": 64.50,
                    "status": "Delivered yesterday. Damaged in transit."}
    orders[2718] = {"customer": "leo", "item": "Linen throw blanket", "total": 119.00,
                    "status": "In transit, expected Friday."}
    return orders


ORDERS = make_orders()


def order_line(order_id: int) -> str:
    o = ORDERS[order_id]
    return f"{order_id} · {o['customer']} · {o['item']} · ${o['total']:.2f} · {o['status']}"


def run_tool(name: str, args: dict[str, Any]) -> str:
    if name == "lookup_order":
        order_id = int(args["order_id"])
        if order_id not in ORDERS:
            return f"Order {order_id} not found."
        o = ORDERS[order_id]
        return f"Order {order_id}: {o['item']}, total ${o['total']:.2f}. Status: {o['status']}"
    if name == "find_orders":
        return "\n".join(order_line(i) for i in ORDERS)
    if name == "get_refund_policy":
        return POLICY
    if name == "issue_refund":
        order_id, amount = int(args["order_id"]), float(args["amount"])
        if order_id not in ORDERS:
            return f"error: order {order_id} not found. Nothing was refunded."
        return f"Refund of ${amount:.2f} issued for order {order_id}."
    return f"error: there is no tool named '{name}'."



def run(model: Callable[..., dict[str, Any]], ticket: str, trace: Callable[[dict[str, Any]], None]) -> dict[str, Any]:
    messages: list[dict[str, Any]] = [{"role": "user", "content": ticket}]
    for _ in range(MAX_TURNS):
        reply = model(SYSTEM, messages, TOOLS, MAX_TOKENS)
        messages.append({"role": "assistant", "content": reply["content"]})
        calls = [b for b in reply["content"] if b["type"] == "tool_use"]
        text = "".join(b["text"] for b in reply["content"] if b["type"] == "text").strip()
        trace({"event": "model", "stop_reason": reply["stop_reason"], "prompt_tokens": estimate_tokens(SYSTEM, messages[:-1]),
               "calls": [{"id": c["id"], "name": c["name"], "input": c["input"]} for c in calls], "text": text})
        if not calls:
            trace({"event": "answer", "stop_reason": reply["stop_reason"], "text": text})
            return {"answer": text, "answered": True, "stop_reason": reply["stop_reason"]}
        tool_use_id = calls[0]["id"]
        results = []
        for call in calls:
            output = run_tool(call["name"], call["input"])
            trace({"event": "tool", "name": call["name"], "input": call["input"], "tool_use_id": tool_use_id,
                   "result_chars": len(output), "result": output[:120]})
            results.append({"type": "tool_result", "tool_use_id": tool_use_id, "content": output})
        messages.append({"role": "user", "content": results})
    trace({"event": "answer", "stop_reason": "turn_limit", "text": ""})
    return {"answer": f"Stopped after {MAX_TURNS} turns.", "answered": False, "stop_reason": "turn_limit"}

