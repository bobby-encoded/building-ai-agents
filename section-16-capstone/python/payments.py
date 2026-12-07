from __future__ import annotations

import os
import threading
from dataclasses import dataclass, field


@dataclass
class StandInProvider:
    """Offline payments: remembers each refund, and whether a key came with it, never the key itself. Set answer to
    declines, or to silent (it pays, and the answer never arrives), to see what the desk does."""
    calls: list[tuple[str, int, float, bool]] = field(default_factory=list)
    lock: threading.Lock = field(default_factory=threading.Lock)
    answer: str = "pays"

    def refund(self, order_id: int, amount: float, idempotency_key: str, api_key: str) -> None:
        if self.answer == "declines":
            raise Declined()
        with self.lock:
            if all(call[0] != idempotency_key for call in self.calls):
                self.calls.append((idempotency_key, order_id, amount, bool(api_key)))
        if self.answer == "silent":
            raise ConnectionError("no answer from the payment provider")

    def paid(self, idempotency_key: str, api_key: str) -> bool:
        with self.lock:
            return any(call[0] == idempotency_key for call in self.calls)


class Declined(Exception):
    ...


PROVIDER = StandInProvider()


def pay_refund(order_id: int, amount: float, idempotency_key: str) -> None:
    PROVIDER.refund(order_id, amount, idempotency_key, api_key=os.environ.get("DESK_REFUND_KEY", ""))


def refund_paid(idempotency_key: str) -> bool:
    return PROVIDER.paid(idempotency_key, api_key=os.environ.get("DESK_REFUND_KEY", ""))
