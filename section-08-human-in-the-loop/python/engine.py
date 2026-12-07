from __future__ import annotations

import hashlib
import json
import os
import random
import sqlite3
import sys
import time
from dataclasses import dataclass, field
from datetime import datetime, timedelta, timezone
from pathlib import Path
from typing import Any, Callable

DB_PATH = Path(os.environ.get("DURABLE_DB") or Path(__file__).with_name("durable.sqlite3"))

SCHEMA = """
CREATE TABLE IF NOT EXISTS runs (
    run_id     TEXT PRIMARY KEY,
    status     TEXT NOT NULL,          -- running | waiting | completed | failed
    input      TEXT NOT NULL,
    output     TEXT,
    waiting_on TEXT,
    updated_at TEXT NOT NULL
);
CREATE TABLE IF NOT EXISTS journal (
    run_id     TEXT NOT NULL,
    step_no    INTEGER NOT NULL,
    step_name  TEXT NOT NULL,
    input_hash TEXT NOT NULL,
    output     TEXT NOT NULL,
    PRIMARY KEY (run_id, step_no)
);
CREATE TABLE IF NOT EXISTS events (       -- external events, e.g. a human approval
    run_id  TEXT NOT NULL,
    name    TEXT NOT NULL,
    payload TEXT NOT NULL,
    PRIMARY KEY (run_id, name)
);
CREATE TABLE IF NOT EXISTS timers (       -- durable timers: the deadline is persisted once
    run_id  TEXT NOT NULL,
    step_no INTEGER NOT NULL,
    due_at  TEXT NOT NULL,
    PRIMARY KEY (run_id, step_no)
);
CREATE TABLE IF NOT EXISTS ledger (       -- side effects, keyed for idempotency
    idempotency_key TEXT PRIMARY KEY,
    run_id          TEXT NOT NULL,
    action          TEXT NOT NULL,
    detail          TEXT NOT NULL,
    created_at      TEXT NOT NULL
);
CREATE TABLE IF NOT EXISTS refunds (      -- the business rule: one refund per order, whichever run asks
    order_id        INTEGER PRIMARY KEY,
    amount          REAL NOT NULL,
    idempotency_key TEXT NOT NULL,
    run_id          TEXT NOT NULL
);
"""


def connect() -> sqlite3.Connection:
    conn = sqlite3.connect(DB_PATH)
    conn.row_factory = sqlite3.Row
    conn.executescript(SCHEMA)
    return conn


def utc_now(offset_days: float = 0.0) -> datetime:
    return datetime.now(timezone.utc) + timedelta(days=offset_days)


def hash_input(value: Any) -> str:
    text = json.dumps(value, sort_keys=True, default=str)
    return hashlib.sha256(text.encode()).hexdigest()[:16]



class TransientError(Exception):

    def __init__(self, status: int, message: str) -> None:
        super().__init__(f"{status} {message}")
        self.status = status


def is_transient(error: Exception) -> bool:
    if isinstance(error, TransientError):
        return True
    try:
        import anthropic
    except ImportError:
        return False
    retryable = (
        anthropic.RateLimitError,
        anthropic.OverloadedError,
        anthropic.InternalServerError,
        anthropic.APITimeoutError,
        anthropic.APIConnectionError,
    )
    return isinstance(error, retryable)


def call_with_retry(
    fn: Callable[[], Any],
    label: str,
    attempts: int = 5,
    base_seconds: float = 0.2,
    cap_seconds: float = 5.0,
) -> Any:
    for attempt in range(1, attempts + 1):
        try:
            return fn()
        except Exception as error:  # noqa: BLE001
            if not is_transient(error) or attempt == attempts:
                raise
            ceiling = min(cap_seconds, base_seconds * (2 ** (attempt - 1)))
            delay = random.uniform(0, ceiling)
            print(f"      retry  {label}: {error} -> attempt {attempt + 1} in {delay:.2f}s")
            time.sleep(delay)
    raise AssertionError("unreachable")



class Suspended(Exception):

    def __init__(self, waiting_on: str) -> None:
        super().__init__(waiting_on)
        self.waiting_on = waiting_on


class NonDeterminismError(Exception):
    pass


@dataclass
class Context:
    conn: sqlite3.Connection
    run_id: str
    crash_at: int | None = None
    clock_offset_days: float = 0.0
    step_no: int = field(default=0)

    def step(self, name: str, fn: Callable[..., Any], *args: Any, retry: bool = True) -> Any:
        self.step_no += 1
        input_hash = hash_input([name, args])
        row = self.conn.execute(
            "SELECT step_name, input_hash, output FROM journal WHERE run_id = ? AND step_no = ?",
            (self.run_id, self.step_no),
        ).fetchone()

        if row is not None:
            if row["step_name"] != name or row["input_hash"] != input_hash:
                raise NonDeterminismError(
                    f"step {self.step_no}: journal has {row['step_name']}, code asked for {name}"
                )
            print(f"  [replay] step {self.step_no:>2} {name}")
            return json.loads(row["output"])

        print(f"  [run]    step {self.step_no:>2} {name}")
        if retry:
            output = call_with_retry(lambda: fn(*args), name)
        else:
            output = fn(*args)

        if self.crash_at == self.step_no:
            print(f"  CRASH    simulated kill -9 after step {self.step_no} ran, before its journal write")
            sys.stdout.flush()
            os._exit(1)

        self._record(name, input_hash, output)
        return output

    def now(self) -> str:
        return self.step("clock", lambda: utc_now(self.clock_offset_days).isoformat(), retry=False)

    def wait_for_event(self, name: str, timeout_days: float) -> dict[str, Any]:
        self.step_no += 1
        row = self.conn.execute(
            "SELECT output FROM journal WHERE run_id = ? AND step_no = ?",
            (self.run_id, self.step_no),
        ).fetchone()
        if row is not None:
            print(f"  [replay] step {self.step_no:>2} wait:{name}")
            return json.loads(row["output"])

        due = utc_now(self.clock_offset_days) + timedelta(days=timeout_days)
        self.conn.execute(
            "INSERT OR IGNORE INTO timers (run_id, step_no, due_at) VALUES (?, ?, ?)",
            (self.run_id, self.step_no, due.isoformat()),
        )
        self.conn.commit()
        due_at = self.conn.execute(
            "SELECT due_at FROM timers WHERE run_id = ? AND step_no = ?",
            (self.run_id, self.step_no),
        ).fetchone()["due_at"]

        event = self.conn.execute(
            "SELECT payload FROM events WHERE run_id = ? AND name = ?",
            (self.run_id, name),
        ).fetchone()
        if event is not None:
            result = {"event": json.loads(event["payload"]), "timed_out": False}
        elif utc_now(self.clock_offset_days) >= datetime.fromisoformat(due_at):
            result = {"event": None, "timed_out": True}
        else:
            left = (datetime.fromisoformat(due_at) - utc_now(self.clock_offset_days)).total_seconds() / 86400
            print(f"  [wait]   step {self.step_no:>2} wait:{name} (deadline in {left:.1f} days)")
            raise Suspended(name)

        print(f"  [run]    step {self.step_no:>2} wait:{name} -> {result}")
        self._record(f"wait:{name}", hash_input(name), result)
        return result

    def _record(self, name: str, input_hash: str, output: Any) -> None:
        self.conn.execute(
            "INSERT INTO journal (run_id, step_no, step_name, input_hash, output) VALUES (?, ?, ?, ?, ?)",
            (self.run_id, self.step_no, name, input_hash, json.dumps(output)),
        )
        self.conn.commit()



def set_status(conn: sqlite3.Connection, run_id: str, status: str, output: Any = None, waiting_on: str | None = None) -> None:
    conn.execute(
        "UPDATE runs SET status = ?, output = ?, waiting_on = ?, updated_at = ? WHERE run_id = ?",
        (status, json.dumps(output) if output is not None else None, waiting_on, utc_now().isoformat(), run_id),
    )
    conn.commit()


def execute(
    conn: sqlite3.Connection,
    run_id: str,
    orchestrator: Callable[[Context, Any], Any],
    crash_at: int | None = None,
    clock_offset_days: float = 0.0,
) -> str:
    row = conn.execute("SELECT input FROM runs WHERE run_id = ?", (run_id,)).fetchone()
    if row is None:
        raise SystemExit(f"unknown run {run_id}")

    ctx = Context(conn, run_id, crash_at=crash_at, clock_offset_days=clock_offset_days)
    set_status(conn, run_id, "running")
    try:
        output = orchestrator(ctx, json.loads(row["input"]))
    except Suspended as suspended:
        set_status(conn, run_id, "waiting", waiting_on=suspended.waiting_on)
        return "waiting"
    except Exception as error:  # noqa: BLE001
        set_status(conn, run_id, "failed", output=str(error))
        raise

    set_status(conn, run_id, "completed", output=output)
    return "completed"
