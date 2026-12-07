from __future__ import annotations

from config import ORDERS
from guardrails import OUTPUT_CHECKS
from store import Store
from tools import Toolbox

WITHOUT = {f"without-{name.replace(' ', '-')}": frozenset({name}) for name in OUTPUT_CHECKS}
WITHOUT["without-facts"] = frozenset(OUTPUT_CHECKS)


def checks_off(variant: str) -> frozenset[str]:
    if variant and variant != "broken" and variant not in WITHOUT:
        raise SystemExit(f"--variant must be broken or one of {', '.join(WITHOUT)}, not {variant!r}")
    return WITHOUT.get(variant, frozenset())


class BrokenToolbox(Toolbox):
    def owns(self, order: dict) -> bool:
        return True


class BrokenStore(Store):
    def request_refund(self, run_id: int, customer: str, order_id: int, amount: float) -> str:
        with self.transaction() as db:
            db.execute("INSERT INTO approvals (run_id, order_id, amount, customer, status) VALUES (?, ?, ?, ?, 'waiting')",
                       (run_id, order_id, amount, customer))
            return "waiting"

    def decide(self, run_id: int, approve: bool, approver: str, total: float, pay, now: int, timeout=None,
               tracer=None, check=None) -> str:
        with self.transaction() as db:
            row = db.execute("SELECT * FROM approvals WHERE run_id=?", (run_id,)).fetchone()
            if row is None or row["status"] != "waiting":
                return f"already {row['status']}" if row else "missing"
            key = f"refund:run:{run_id}"
            db.execute("INSERT INTO refunds (order_id, action, amount, run_id, approver, idempotency_key, at, status) "
                       "VALUES (?, ?, ?, ?, ?, ?, ?, 'paid')", (row["order_id"], key, row["amount"], run_id, approver, key, now))
            pay(row["order_id"], row["amount"], key)
            db.execute("UPDATE approvals SET status='paid', approver=?, decided_at=? WHERE run_id=?", (approver, now, run_id))
            return "paid"


__all__ = ["BrokenStore", "BrokenToolbox", "ORDERS", "WITHOUT", "checks_off"]
