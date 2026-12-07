from __future__ import annotations

import os
import sqlite3
from pathlib import Path
from datetime import datetime, timezone

from langchain_core.tools import tool

ORDERS: dict[int, dict] = {
    3141: {"item": "Ceramic pour-over set", "total": 64.50,
           "status": "Delivered yesterday. Customer reported damage in transit."},
    2718: {"item": "Linen throw blanket", "total": 119.00,
           "status": "In transit, expected Friday."},
}

REFUND_POLICY = (
    "Items damaged in transit get a full refund within 30 days of delivery. "
    "Refunds reach the card in 5-7 business days. One refund per order."
)

STATE = Path(os.environ.get("LANGGRAPH_STATE") or Path(__file__).parent)
LEDGER_DB = str(STATE / "ledger.sqlite3")


@tool
def lookup_order(order_id: int) -> str:
    """Look up one order by its numeric id. Use this before answering anything about an order.

    order_id: the order number, digits only (e.g. 3141), no '#'.
    """
    order = ORDERS.get(order_id)
    if order is None:
        return f"No order {order_id}. Ask the customer to check the 4-digit order number."
    return f"Order {order_id}: {order['item']}, total ${order['total']:.2f}. Status: {order['status']}"


@tool
def get_refund_policy() -> str:
    """Return Ladle & Loom's refund policy. Read it before deciding whether a refund is allowed."""
    return REFUND_POLICY


@tool
def issue_refund(order_id: int, amount: float) -> str:
    """IRREVERSIBLE: refund money to the customer's card. A human must approve this first.

    order_id: the order number, digits only.
    amount: must equal the order total from lookup_order.
    """
    raise RuntimeError("issue_refund runs only through the approval node")


def _connect() -> sqlite3.Connection:
    conn = sqlite3.connect(LEDGER_DB)
    conn.execute(
        "CREATE TABLE IF NOT EXISTS refunds ("
        " idempotency_key TEXT PRIMARY KEY, order_id INTEGER NOT NULL UNIQUE, amount REAL, at TEXT)"
    )
    return conn


def refund(order_id: int, amount: float, idempotency_key: str) -> str:
    order = ORDERS.get(order_id)
    if order is None:
        return f"Refund rejected: no order {order_id}. Do not retry."
    if abs(order["total"] - amount) > 0.001:
        return f"Refund rejected: amount must equal the order total ${order['total']:.2f}. Do not retry."
    stamp = datetime.now(timezone.utc).isoformat(timespec="seconds")
    with _connect() as conn:
        try:
            conn.execute("INSERT INTO refunds VALUES (?, ?, ?, ?)", (idempotency_key, order_id, amount, stamp))
        except sqlite3.IntegrityError:
            key, paid, at = conn.execute(
                "SELECT idempotency_key, amount, at FROM refunds WHERE idempotency_key = ? OR order_id = ?",
                (idempotency_key, order_id),
            ).fetchone()
            if key == idempotency_key:
                return f"Refund already issued at {at} (same idempotency key, nothing charged twice)."
            return (f"Refund refused: order {order_id} was already refunded ${paid:.2f} at {at} under key {key}. "
                    "One refund per order. Do not retry; tell the customer it is already refunded.")
    return f"Refunded ${amount:.2f} for order {order_id}. It reaches the card in 5-7 business days."


def ledger_rows() -> list[tuple]:
    with _connect() as conn:
        return conn.execute("SELECT idempotency_key, order_id, amount, at FROM refunds").fetchall()


SAFE_TOOLS = [lookup_order, get_refund_policy]
ALL_TOOLS = [lookup_order, get_refund_policy, issue_refund]
