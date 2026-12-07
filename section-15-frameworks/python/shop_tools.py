from __future__ import annotations

import re

ORDERS = {
    3141: {"item": "Ceramic pour-over set", "total": 64.50, "status": "Delivered yesterday. Damaged in transit."},
    2718: {"item": "Linen throw blanket", "total": 119.00, "status": "In transit, expected Friday."},
}
POLICY = "Items damaged in transit get a full refund within 30 days of delivery. Card refunds take 5-7 business days."
INSTRUCTIONS = ("You are Ladle & Loom's support agent. Look up the order and read the refund policy before any refund. "
                "When the policy allows a refund, call issue_refund: a person approves it before any money moves. Answer in one or two sentences.")
REFUNDS: list[str] = []


def lookup_order(order_id: int) -> str:
    order = ORDERS.get(order_id)
    if order is None:
        return f"Order {order_id} not found."
    return f"Order {order_id}: {order['item']}, total ${order['total']:.2f}. Status: {order['status']}"


def get_refund_policy() -> str:
    return POLICY


def issue_refund(order_id: int, amount: float) -> str:
    order = ORDERS.get(order_id)
    if order is None or "Damaged" not in order["status"]:
        return f"Refused: order {order_id} isn't eligible."
    if round(amount, 2) != order["total"]:
        return f"Refused: the amount must equal the order total ${order['total']:.2f}."
    if any(r.startswith(f"{order_id}:") for r in REFUNDS):
        return f"Refused: order {order_id} was already refunded."
    REFUNDS.append(f"{order_id}:{amount:.2f}")
    return f"Refunded ${amount:.2f} for order {order_id}. Reference RF-{order_id}."


def next_step(ticket: str, done: dict[str, str]) -> tuple[str, dict] | str:
    match = re.search(r"\b(\d{4})\b", ticket)
    if not match:
        return "Which order is this about? Please share the order number."
    order_id = int(match.group(1))
    if "lookup_order" not in done:
        return "lookup_order", {"order_id": order_id}
    if "not found" in done["lookup_order"]:
        return f"I can't find order {order_id}. Could you check the number?"
    if not re.search(r"refund|cracked|broken", ticket, re.IGNORECASE):
        status = done["lookup_order"].split("Status: ", 1)[1]
        return f"Order {order_id}: {status}"
    if "get_refund_policy" not in done:
        return "get_refund_policy", {}
    if "issue_refund" not in done:
        total = float(re.search(r"total \$(\d+\.\d{2})", done["lookup_order"]).group(1))
        return "issue_refund", {"order_id": order_id, "amount": total}
    if done["issue_refund"].startswith("Refunded"):
        total = float(re.search(r"total \$(\d+\.\d{2})", done["lookup_order"]).group(1))
        return f"Your refund of ${total:.2f} for order {order_id} is on its way. It reaches your card in 5-7 business days."
    return "A person from our team will follow up today."
