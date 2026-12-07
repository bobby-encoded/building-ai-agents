from __future__ import annotations

import hashlib
import hmac
import json
import os

from store import Store

DEV_KEY = "dev-audit-key-not-secret"


def canonical(seq: int, at: int, actor: str, customer: str, run_id: int, event: dict) -> str:
    body = {"seq": seq, "at": at, "actor": actor, "customer": customer, "run_id": run_id, "event": event}
    return json.dumps(body, sort_keys=True, separators=(",", ":"), ensure_ascii=False)


class AuditLog:
    def __init__(self, store: Store, key: str | None = None) -> None:
        self.store = store
        self.key = (key or os.environ.get("DESK_AUDIT_KEY") or DEV_KEY).encode()

    def _mac(self, previous: str, row: str) -> str:
        return hmac.new(self.key, (previous + row).encode(), hashlib.sha256).hexdigest()

    def append(self, actor: str, customer: str, run_id: int, events: list[dict], now: int) -> tuple[int, int]:
        with self.store.transaction() as db:
            last = db.execute("SELECT seq, mac FROM audit ORDER BY seq DESC LIMIT 1").fetchone()
            seq, previous = (last["seq"], last["mac"]) if last else (0, "start")
            first = seq + 1
            for event in events:
                seq += 1
                previous = self._mac(previous, canonical(seq, now, actor, customer, run_id, event))
                db.execute("INSERT INTO audit (seq, at, actor, customer, run_id, event, mac) VALUES (?, ?, ?, ?, ?, ?, ?)",
                           (seq, now, actor, customer, run_id, json.dumps(event, sort_keys=True), previous))
            return first, seq

    def verify(self) -> int:
        previous, expected = "start", 1
        for row in self.store.audit_rows():
            event = json.loads(row["event"])
            mac = self._mac(previous, canonical(row["seq"], row["at"], row["actor"], row["customer"], row["run_id"], event))
            if row["seq"] != expected or not hmac.compare_digest(mac, row["mac"]):
                return row["seq"]
            previous, expected = row["mac"], expected + 1
        return 0

    def events(self) -> list[dict]:
        return [{"seq": r["seq"], "actor": r["actor"], "customer": r["customer"], "run_id": r["run_id"],
                 **json.loads(r["event"])} for r in self.store.audit_rows()]
