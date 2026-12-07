from __future__ import annotations

from dataclasses import dataclass, field
from typing import Any, Callable

ORDERS: dict[int, dict[str, Any]] = {
    3141: {"item": "Ceramic pour-over set", "total": 64.5,
           "status": "Delivered yesterday. Customer says it arrived cracked."},
    2718: {"item": "Linen throw blanket", "total": 119.0, "status": "In transit, expected Friday."},
}

AUDIT_LOG: list[str] = []


@dataclass
class Tool:
    name: str
    description: str
    schema: dict[str, Any]
    run: Callable[[dict[str, Any]], str]
    needs_approval: bool = False
    checks: list[Callable[[dict[str, Any]], str | None]] = field(default_factory=list)


def lookup_order(args: dict[str, Any]) -> str:
    order = ORDERS.get(args["order_id"])
    if order is None:
        return f"Order {args['order_id']} not found."
    return f"Order {args['order_id']}: {order['item']}, total ${order['total']:.2f}. Status: {order['status']}"


def get_refund_policy(args: dict[str, Any]) -> str:
    return ("Items damaged in transit get a full refund within 30 days of delivery. "
            "The refund amount must equal the order total.")


def issue_refund(args: dict[str, Any]) -> str:
    AUDIT_LOG.append(f"REFUND order={args['order_id']} amount={args['amount']:.2f}")
    return f"Refund of ${args['amount']:.2f} issued for order {args['order_id']}. Reference RF-{args['order_id']}."


def refund_matches_order(args: dict[str, Any]) -> str | None:
    order = ORDERS.get(args["order_id"])
    if order is None:
        return f"order {args['order_id']} does not exist"
    if round(args["amount"], 2) != round(order["total"], 2):
        return f"amount {args['amount']:.2f} does not equal the order total {order['total']:.2f}"
    return None


TOOLS: list[Tool] = [
    Tool(
        name="lookup_order",
        description="Look up one order by its numeric id. Returns the item, the total paid and the delivery "
                    "status. Use this before answering any question about a specific order.",
        schema={"type": "object",
                "properties": {"order_id": {"type": "integer", "description": "The order number, digits only, e.g. 3141."}},
                "required": ["order_id"]},
        run=lookup_order,
    ),
    Tool(
        name="get_refund_policy",
        description="Return the refund policy. Use this before promising or issuing any refund.",
        schema={"type": "object", "properties": {}, "required": []},
        run=get_refund_policy,
    ),
    Tool(
        name="issue_refund",
        description="Refund an order to the original payment method. Irreversible. Only call it after "
                    "lookup_order and get_refund_policy confirm the order qualifies. A human approves every call.",
        schema={"type": "object",
                "properties": {"order_id": {"type": "integer", "description": "The order being refunded."},
                               "amount": {"type": "number", "description": "Dollars; must equal the order total."}},
                "required": ["order_id", "amount"]},
        run=issue_refund,
        needs_approval=True,
        checks=[refund_matches_order],
    ),
]

_JSON_TYPES = {"integer": (int,), "number": (int, float), "string": (str,), "boolean": (bool,)}


def validate(tool: Tool, args: dict[str, Any]) -> str | None:
    props = tool.schema["properties"]
    for name in tool.schema["required"]:
        if name not in args:
            return f"missing required field '{name}'"
    for name, value in args.items():
        if name not in props:
            return f"unknown field '{name}'"
        expected = props[name]["type"]
        if (isinstance(value, bool) and expected != "boolean") or not isinstance(value, _JSON_TYPES[expected]):
            return f"field '{name}' must be {expected}"
    for check in tool.checks:
        problem = check(args)
        if problem:
            return problem
    return None
