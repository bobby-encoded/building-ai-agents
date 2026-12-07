from __future__ import annotations

import json
import sqlite3
import threading
from contextlib import contextmanager
from pathlib import Path

PAY_TIMEOUT = 10.0

SCHEMA = """
CREATE TABLE IF NOT EXISTS runs (
  id INTEGER PRIMARY KEY AUTOINCREMENT, customer TEXT NOT NULL, ticket TEXT NOT NULL, route TEXT NOT NULL DEFAULT '',
  status TEXT NOT NULL DEFAULT 'working', reply TEXT NOT NULL DEFAULT '', cites TEXT NOT NULL DEFAULT '[]',
  handoff TEXT NOT NULL DEFAULT '', model TEXT NOT NULL DEFAULT '', cost REAL NOT NULL DEFAULT 0,
  seconds REAL NOT NULL DEFAULT 0, estimated INTEGER NOT NULL DEFAULT 0, created_at INTEGER NOT NULL,
  events TEXT NOT NULL DEFAULT '[]', trace TEXT NOT NULL DEFAULT '');
CREATE TABLE IF NOT EXISTS turns (
  id INTEGER PRIMARY KEY AUTOINCREMENT, customer TEXT NOT NULL, role TEXT NOT NULL, text TEXT NOT NULL,
  run_id INTEGER NOT NULL, at INTEGER NOT NULL, note TEXT NOT NULL DEFAULT '');
CREATE TABLE IF NOT EXISTS counters (
  customer TEXT NOT NULL, day TEXT NOT NULL, n INTEGER NOT NULL, PRIMARY KEY (customer, day));
CREATE TABLE IF NOT EXISTS approvals (
  run_id INTEGER PRIMARY KEY, order_id INTEGER NOT NULL, amount REAL NOT NULL, customer TEXT NOT NULL,
  status TEXT NOT NULL, approver TEXT NOT NULL DEFAULT '', decided_at INTEGER NOT NULL DEFAULT 0);
CREATE TABLE IF NOT EXISTS refunds (
  order_id INTEGER NOT NULL, action TEXT NOT NULL, amount REAL NOT NULL, run_id INTEGER NOT NULL,
  approver TEXT NOT NULL, idempotency_key TEXT NOT NULL, at INTEGER NOT NULL, status TEXT NOT NULL DEFAULT 'pending',
  PRIMARY KEY (order_id, action));
CREATE TABLE IF NOT EXISTS memories (
  id INTEGER PRIMARY KEY AUTOINCREMENT, customer TEXT NOT NULL, fact TEXT NOT NULL, run_id INTEGER NOT NULL,
  saved_at INTEGER NOT NULL, expires_at INTEGER NOT NULL);
CREATE TABLE IF NOT EXISTS audit (
  seq INTEGER PRIMARY KEY, at INTEGER NOT NULL, actor TEXT NOT NULL, customer TEXT NOT NULL, run_id INTEGER NOT NULL,
  event TEXT NOT NULL, mac TEXT NOT NULL);
"""


def run_name(run_id: int) -> str:
    return f"r-{run_id:04d}"


def run_number(name: str) -> int:
    return int(name[2:]) if name.startswith("r-") and name[2:].isdigit() else 0


class Store:
    def __init__(self, path: str | Path = ":memory:") -> None:
        self.path = str(path)
        self.lock = threading.RLock()
        self.depth = 0
        if self.path.startswith("postgresql://"):
            from knowledge import build
            from pgdb import Database
            dialect = build("postgres")
            self.db = Database(self.path, dialect)
            self.begin = ["BEGIN", dialect.lock_sql()]
            with self.transaction():
                self.db.executescript(dialect.schema())
            return
        self.db = sqlite3.connect(self.path, check_same_thread=False, isolation_level=None)
        self.db.row_factory = sqlite3.Row
        self.begin = ["BEGIN IMMEDIATE"]
        if self.path != ":memory:":
            self.db.execute("PRAGMA journal_mode=WAL")
        self.db.executescript(SCHEMA)

    @contextmanager
    def transaction(self):
        """BEGIN IMMEDIATE takes the write lock at the start, so two writers queue instead of interleaving. Inside
        another transaction, this one joins it: everything commits together or rolls back together."""
        with self.lock:
            if self.depth:
                self.depth += 1
                try:
                    yield self.db
                finally:
                    self.depth -= 1
                return
            for statement in self.begin:
                self.db.execute(statement)
            self.depth = 1
            try:
                yield self.db
                self.db.execute("COMMIT")
            except BaseException:
                self.db.execute("ROLLBACK")
                raise
            finally:
                self.depth = 0

    def close(self) -> None:
        self.db.close()

    def new_run(self, customer: str, ticket: str, now: int) -> int:
        with self.transaction() as db:
            return db.execute("INSERT INTO runs (customer, ticket, created_at) VALUES (?, ?, ?) RETURNING id",
                              (customer, ticket, now)).fetchone()[0]

    def save_run(self, run) -> None:
        with self.transaction() as db:
            db.execute("UPDATE runs SET route=?, status=?, reply=?, cites=?, handoff=?, model=?, cost=?, seconds=?, "
                       "estimated=?, events=?, trace=? WHERE id=?",
                       (run.route, run.status, run.reply, json.dumps(run.cites), run.handoff, run.model, run.cost,
                        run.seconds, int(run.estimated), json.dumps(run.events), run.trace, run.id))

    def update_reply(self, run_id: int, status: str, reply: str, handoff: str = "") -> None:
        with self.transaction() as db:
            db.execute("UPDATE runs SET status=?, reply=?, handoff=? WHERE id=?", (status, reply, handoff, run_id))

    def run_row(self, run_id: int) -> sqlite3.Row | None:
        with self.lock:
            return self.db.execute("SELECT * FROM runs WHERE id=?", (run_id,)).fetchone()

    def all_runs(self) -> list[sqlite3.Row]:
        with self.lock:
            return self.db.execute("SELECT * FROM runs ORDER BY id").fetchall()

    def count_ticket(self, customer: str, day: str) -> int:
        with self.transaction() as db:
            return db.execute("INSERT INTO counters (customer, day, n) VALUES (?, ?, 1) "
                              "ON CONFLICT (customer, day) DO UPDATE SET n = counters.n + 1 RETURNING n",
                              (customer, day)).fetchone()[0]

    def history(self, customer: str, since: int, limit: int) -> list[tuple[str, str, str, str]]:
        with self.lock:
            rows = self.db.execute("SELECT t.role, t.text, t.note, r.status FROM turns t JOIN runs r ON r.id = t.run_id "
                                   "WHERE t.customer=? AND t.at>=? ORDER BY t.id DESC LIMIT ?",
                                   (customer, since, limit)).fetchall()
        return [(r["role"], r["text"], r["note"], r["status"]) for r in reversed(rows)]

    def add_turns(self, customer: str, run_id: int, ticket: str, reply: str, note: str, now: int) -> None:
        with self.transaction() as db:
            db.execute("INSERT INTO turns (customer, role, text, run_id, at) VALUES (?, 'user', ?, ?, ?)",
                       (customer, ticket, run_id, now))
            db.execute("INSERT INTO turns (customer, role, text, run_id, at, note) VALUES (?, 'assistant', ?, ?, ?, ?)",
                       (customer, reply, run_id, now, note))

    def add_memory(self, customer: str, fact: str, run_id: int, now: int, expires_at: int) -> None:
        with self.transaction() as db:
            db.execute("INSERT INTO memories (customer, fact, run_id, saved_at, expires_at) VALUES (?, ?, ?, ?, ?)",
                       (customer, fact, run_id, now, expires_at))

    def memories(self, customer: str, now: int) -> list[tuple[str, str]]:
        with self.lock:
            rows = self.db.execute("SELECT fact, run_id FROM memories WHERE customer=? AND expires_at>? ORDER BY id",
                                   (customer, now)).fetchall()
        return [(r["fact"], run_name(r["run_id"])) for r in rows]

    def forget(self, customer: str) -> int:
        with self.transaction() as db:
            return db.execute("DELETE FROM memories WHERE customer=?", (customer,)).rowcount

    def request_refund(self, run_id: int, customer: str, order_id: int, amount: float) -> str:
        with self.transaction() as db:
            if db.execute("SELECT 1 FROM refunds WHERE order_id=? AND action='refund' AND status='paid'",
                          (order_id,)).fetchone():
                return "already_refunded"
            if db.execute("SELECT 1 FROM approvals WHERE order_id=? AND status IN ('waiting', 'paying', 'unknown')",
                          (order_id,)).fetchone():
                return "already_waiting"
            db.execute("INSERT INTO approvals (run_id, order_id, amount, customer, status) VALUES (?, ?, ?, ?, 'waiting')",
                       (run_id, order_id, amount, customer))
            return "waiting"

    def approval(self, run_id: int) -> sqlite3.Row | None:
        with self.lock:
            return self.db.execute("SELECT * FROM approvals WHERE run_id=?", (run_id,)).fetchone()

    def waiting(self) -> list[sqlite3.Row]:
        with self.lock:
            return self.db.execute("SELECT * FROM approvals WHERE status='waiting' ORDER BY run_id").fetchall()

    def unsettled(self) -> list[sqlite3.Row]:
        with self.lock:
            return self.db.execute("SELECT * FROM approvals WHERE status IN ('unknown', 'paying') ORDER BY run_id").fetchall()

    def refund_state(self, order_id: int) -> str:
        with self.lock:
            if self.db.execute("SELECT 1 FROM refunds WHERE order_id=? AND status='paid'", (order_id,)).fetchone():
                return "paid"
            if self.db.execute("SELECT 1 FROM approvals WHERE order_id=? AND status IN ('waiting', 'paying', 'unknown')",
                               (order_id,)).fetchone():
                return "waiting for approval"
            return "none"

    def decide(self, run_id: int, approve: bool, approver: str, total: float, pay, now: int,
               timeout: float = PAY_TIMEOUT, tracer=None, check=None) -> str:
        with self.transaction() as db:
            row = db.execute("SELECT * FROM approvals WHERE run_id=?", (run_id,)).fetchone()
            if row is None:
                return "missing"
            if row["status"] not in ("waiting", "unknown"):
                return f"already {row['status']}"
            unknown = row["status"] == "unknown"
            order_id, amount = row["order_id"], row["amount"]
            key = f"refund:order:{order_id}"
            db.execute("UPDATE approvals SET status='paying' WHERE run_id=?", (run_id,))
            if not approve and not unknown:
                db.execute("UPDATE approvals SET status='rejected', approver=?, decided_at=? WHERE run_id=?",
                           (approver, now, run_id))
                return "rejected"
            if approve and not unknown:
                refunded = db.execute("SELECT COALESCE(SUM(amount), 0) FROM refunds WHERE order_id=? AND status IN "
                                      "('paid', 'pending')", (order_id,)).fetchone()[0]
                if refunded > 0 or refunded + amount > total + 0.005:
                    db.execute("UPDATE approvals SET status='duplicate', approver=?, decided_at=? WHERE run_id=?",
                               (approver, now, run_id))
                    return "duplicate"
                db.execute("INSERT INTO refunds (order_id, action, amount, run_id, approver, idempotency_key, at, "
                           "status) VALUES (?, 'refund', ?, ?, ?, ?, ?, 'pending') ON CONFLICT (order_id, action) DO "
                           "UPDATE SET amount=excluded.amount, run_id=excluded.run_id, approver=excluded.approver, "
                           "at=excluded.at, status='pending'", (order_id, amount, run_id, approver, key, now))
                db.execute("UPDATE approvals SET approver=?, decided_at=? WHERE run_id=?", (approver, now, run_id))
        if not approve:
            paid = ask_provider(check, key, timeout)
            with self.transaction() as db:
                if paid:
                    db.execute("UPDATE refunds SET status='paid' WHERE order_id=? AND action='refund'", (order_id,))
                    db.execute("UPDATE approvals SET status='paid' WHERE run_id=?", (run_id,))
                    return "settled"
                db.execute("UPDATE approvals SET status='unknown' WHERE run_id=?", (run_id,))
                return "unsettled"
        outcome, why = send_payment(pay, order_id, amount, key, timeout, tracer)
        with self.transaction() as db:
            if outcome == "declined":
                db.execute("UPDATE refunds SET status='failed' WHERE order_id=? AND action='refund'", (order_id,))
                db.execute("UPDATE approvals SET status='waiting', approver='', decided_at=0 WHERE run_id=?", (run_id,))
                return f"failed: {why}"
            if outcome == "unknown":
                db.execute("UPDATE approvals SET status='unknown' WHERE run_id=?", (run_id,))
                return f"unknown: {why}"
            db.execute("UPDATE refunds SET status='paid' WHERE order_id=? AND action='refund'", (order_id,))
            db.execute("UPDATE approvals SET status='paid', approver=?, decided_at=? WHERE run_id=?",
                       (approver, now, run_id))
            return "paid"

    def settle(self, run_id: int, paid: bool, now: int, timeout: float = PAY_TIMEOUT, check=None) -> str:
        def settleable(db) -> str:
            row = db.execute("SELECT * FROM approvals WHERE run_id=?", (run_id,)).fetchone()
            if row is None:
                return "missing"
            if row["status"] not in ("unknown", "paying"):
                return f"already {row['status']}"
            if row["status"] == "paying" and now - row["decided_at"] <= timeout:
                return "in flight"
            return ""

        with self.transaction() as db:
            stop = settleable(db)
            if stop:
                return stop
            order_id = db.execute("SELECT order_id FROM approvals WHERE run_id=?", (run_id,)).fetchone()[0]
            if paid:
                db.execute("UPDATE refunds SET status='paid' WHERE order_id=? AND action='refund'", (order_id,))
                db.execute("UPDATE approvals SET status='paid' WHERE run_id=?", (run_id,))
                return "paid"
        if ask_provider(check, f"refund:order:{order_id}", timeout):
            return "provider says paid"
        with self.transaction() as db:
            stop = settleable(db)
            if stop:
                return stop
            db.execute("UPDATE refunds SET status='failed' WHERE order_id=? AND action='refund'", (order_id,))
            db.execute("UPDATE approvals SET status='waiting', approver='', decided_at=0 WHERE run_id=?", (run_id,))
            return "unpaid"

    def refunds(self) -> list[sqlite3.Row]:
        with self.lock:
            return self.db.execute("SELECT * FROM refunds WHERE status='paid' ORDER BY at, order_id").fetchall()

    def refunded(self, order_id: int) -> float:
        with self.lock:
            return self.db.execute("SELECT COALESCE(SUM(amount), 0) FROM refunds WHERE order_id=? AND status='paid'",
                                   (order_id,)).fetchone()[0]

    def audit_rows(self) -> list[sqlite3.Row]:
        with self.lock:
            return self.db.execute("SELECT * FROM audit ORDER BY seq").fetchall()


def send_payment(pay, order_id: int, amount: float, key: str, timeout: float, tracer=None) -> tuple[str, str]:
    from opentelemetry.trace import NoOpTracer, SpanKind, Status, StatusCode

    from payments import Declined
    from tools import call_with_timeout

    def attempt() -> dict:
        try:
            pay(order_id, amount, key)
            return {"outcome": "paid", "why": ""}
        except Declined:
            return {"outcome": "declined", "why": "the provider declined it"}

    with (tracer or NoOpTracer()).start_as_current_span("payment refund", kind=SpanKind.CLIENT, attributes={
            "app.payment.order_id": order_id, "app.payment.idempotency_key": key}) as span:
        result, failed = call_with_timeout(attempt, timeout)
        outcome, why = (result["outcome"], result["why"]) if result else ("unknown", failed)
        span.set_attribute("app.payment.result", f"{outcome}: {why}" if why else outcome)
        if outcome != "paid":
            span.set_status(Status(StatusCode.ERROR, why))
        return outcome, why


def ask_provider(check, key: str, timeout: float) -> bool:
    from payments import refund_paid
    from tools import call_with_timeout

    result, _ = call_with_timeout(lambda: {"paid": (check or refund_paid)(key)}, timeout)
    return bool(result and result["paid"])
