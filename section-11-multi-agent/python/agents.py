from __future__ import annotations

import re
from dataclasses import dataclass, field

ORDERS = {
    3141: {"item": "Ceramic pour-over set", "total": 64.50, "status": "damaged"},
    2718: {"item": "Linen throw blanket", "total": 119.00, "status": "in transit, expected Friday"},
}
PROMPT_TOKENS = {"generalist": 2400, "router": 150, "refunds": 900, "shipping": 700, "supervisor": 500}
FAST, SMART = "fast", "smart"
PRICE = {FAST: (0.10, 0.50), SMART: (2.00, 10.00)}
LATENCY_MS = {FAST: 400, SMART: 1200}


@dataclass
class Meter:
    """What the run would have cost with real models: calls, tokens, dollars, and latency on the critical path."""
    calls: int = 0
    tokens: int = 0
    cost: float = 0.0
    latency_ms: int = 0

    def call(self, agent: str, tier: str, ticket: str, output_tokens: int = 60, parallel: bool = False) -> None:
        tokens_in = PROMPT_TOKENS[agent] + len(ticket) // 4
        self.calls += 1
        self.tokens += tokens_in + output_tokens
        self.cost += (tokens_in * PRICE[tier][0] + output_tokens * PRICE[tier][1]) / 1_000_000
        if not parallel:
            self.latency_ms += LATENCY_MS[tier]


@dataclass
class Shared:
    """State every agent in the run can see: what's been done, so a retry never repeats a side effect."""
    done: dict[str, str] = field(default_factory=dict)
    refunds: list[str] = field(default_factory=list)
    escalated: list[str] = field(default_factory=list)
    trajectory: list[dict] = field(default_factory=list)


class SpecialistDown(Exception):
    pass



def refund(order_id: int, amount: float, shared: Shared) -> str:
    key = f"refund:{order_id}"
    if key in shared.done:
        return shared.done[key]
    order = ORDERS.get(order_id)
    if order is None or order["status"] != "damaged":
        result = f"Order {order_id} isn't eligible for a refund."
    else:
        shared.refunds.append(f"{order_id}:{amount:.2f}")
        result = f"Refund of ${amount:.2f} for order {order_id} is waiting for a person's approval."
    shared.done[key] = result
    return result


def lookup(order_id: int) -> str:
    order = ORDERS.get(order_id)
    if order is None:
        return f"Order {order_id} not found."
    return f"Order {order_id}: {order['item']}, total ${order['total']:.2f}, status: {order['status']}."


def track(order_id: int) -> str:
    order = ORDERS.get(order_id)
    return f"Order {order_id} is {order['status']}." if order else f"Order {order_id} not found."


def parts(ticket: str) -> list[tuple[str, int]]:
    found = []
    for clause in re.split(r"\band\b|;", ticket, flags=re.IGNORECASE):
        order = re.search(r"\b(\d{4})\b", clause)
        if order:
            kind = "refunds" if re.search(r"refund|cracked|broken|damaged", clause, re.IGNORECASE) else "shipping"
            found.append((kind, int(order.group(1))))
    return found


TOOLS_FOR = {"generalist": {"lookup_order", "issue_refund"},
             "refunds": {"lookup_order", "issue_refund"},
             "shipping": {"lookup_order"}}


class ToolNotAllowed(Exception):
    pass


def call_tool(agent: str, tool: str, args: dict, shared: Shared) -> str:
    if tool not in TOOLS_FOR[agent]:
        raise ToolNotAllowed(f"{agent} has no {tool} tool")
    output = refund(args["order_id"], args["amount"], shared) if tool == "issue_refund" else lookup(args["order_id"])
    shared.trajectory.append({"tool": tool, "input": dict(args), "output": output})
    return output


ASK = "What's your order number? It's in your confirmation email."


def do(kind: str, order_id: int, shared: Shared, agent: str | None = None) -> str:
    agent = agent or kind
    call_tool(agent, "lookup_order", {"order_id": order_id}, shared)
    order = ORDERS.get(order_id)
    if kind == "refunds" and order and order["status"] == "damaged":
        return call_tool(agent, "issue_refund", {"order_id": order_id, "amount": order["total"]}, shared)
    if kind == "refunds" and order:
        return f"Order {order_id} isn't eligible for a refund."
    return track(order_id)



def generalist(ticket: str, meter: Meter, shared: Shared) -> str:
    meter.call("generalist", SMART, ticket)
    for _ in parts(ticket):
        meter.call("generalist", SMART, ticket)
    return " ".join(do(k, o, shared, agent="generalist") for k, o in parts(ticket)) or ASK



def routed(ticket: str, meter: Meter, shared: Shared) -> str:
    meter.call("router", FAST, ticket, output_tokens=5)
    found = parts(ticket)
    if not found:
        return ASK
    kind, order = found[0]
    meter.call(kind, FAST if kind == "shipping" else SMART, ticket)
    return do(kind, order, shared)



def handoff_note(customer: str, kind: str, order_id: int | None, ticket: str) -> str:
    return f"customer={customer}; task={kind}; order={'not given' if order_id is None else order_id}; their words: \"{ticket}\""


def order_in(note: str) -> int | None:
    found = re.search(r"\border=(\d+)", note) or re.search(r"\b(\d{4})\b", note)
    return int(found.group(1)) if found else None


@dataclass
class Faults:
    """Ways a specialist can fail, for the demos and tests (11.4)."""
    flaky: set[str] = field(default_factory=set)
    after_effect: set[str] = field(default_factory=set)
    broken: set[str] = field(default_factory=set)


def specialist(kind: str, note: str, attempt: int, shared: Shared, faults: Faults) -> str:
    if kind in faults.broken or (kind in faults.flaky and attempt == 1):
        raise SpecialistDown(f"{kind} timed out")
    order = order_in(note)
    result = do(kind, order, shared) if order is not None else ASK
    if kind in faults.after_effect and attempt == 1:
        raise SpecialistDown(f"{kind} timed out after doing the work")
    return result


def supervisor(ticket: str, meter: Meter, shared: Shared, customer: str = "maya", faults: Faults | None = None,
               log=lambda *_: None) -> str:
    faults = faults or Faults()
    meter.call("supervisor", SMART, ticket)
    answers = []
    for i, (kind, order) in enumerate(parts(ticket)):
        note = handoff_note(customer, kind, order, ticket)
        log(f"handoff   {note}")
        for attempt in (1, 2):
            meter.call(kind, FAST if kind == "shipping" else SMART, note, parallel=i > 0)
            try:
                answers.append(specialist(kind, note, attempt, shared, faults))
                break
            except SpecialistDown as error:
                log(f"failure   {error} (attempt {attempt})")
        else:
            shared.escalated.append(f"{kind} for order {order}")
            answers.append(f"A person will follow up about order {order}.")
    meter.call("supervisor", SMART, ticket)
    return " ".join(answers) or ASK
