"""
CLI for the durable refund agent.

  uv run durable.py run [--ticket TEXT] [--crash-at N] [--flaky] [--live]   start a new run
  uv run durable.py resume RUN_ID [--crash-at N]                   re-run after a crash (replays the journal)
  uv run durable.py approve RUN_ID [--crash-at N] | reject RUN_ID  raise the external "approval" event
  uv run durable.py tick [--pretend-days N]                        timer sweep: wake runs whose deadline passed
  uv run durable.py review RUN_ID                                  what the approver sees: a parked run, or a hand-off
  add --email-down to run, approve or resume: the mail service fails every try
  uv run durable.py status [RUN_ID]                                runs, or one run's journal
  uv run durable.py ledger                                         every side effect that actually happened
  uv run durable.py reset                                          delete the database
"""

from __future__ import annotations

import argparse
import json
import os
import secrets
import sys
from datetime import datetime
from pathlib import Path

from engine import DB_PATH, connect, execute, utc_now
import refund_agent as agent
from refund_agent import (approval_request, customer_message, describe_journal, handoffs, pending_refund, refund_agent,
                          render_approval, render_handoff)

DEFAULT_TICKET = "Order 3141 arrived cracked. I want a refund."


def load_dotenv(path: Path) -> None:
    if path.exists():
        for line in path.read_text().splitlines():
            key, _, value = line.strip().partition("=")
            if value and not key.startswith("#") and key not in os.environ:
                os.environ[key] = value


def start(args: argparse.Namespace) -> None:
    run_id = args.run_id or "r-" + secrets.token_hex(3)
    if args.live and not os.environ.get("ANTHROPIC_API_KEY"):
        print("✗ --live needs ANTHROPIC_API_KEY (put it in .env at the repo root)")
        raise SystemExit(1)
    run_input = {"ticket": args.ticket, "flaky": args.flaky, "live": args.live}
    with connect() as conn:
        conn.execute(
            "INSERT INTO runs (run_id, status, input, updated_at) VALUES (?, 'running', ?, ?)",
            (run_id, json.dumps(run_input), utc_now().isoformat()),
        )
        conn.commit()
        print(f"run {run_id} started ({'live Claude' if args.live else 'offline scripted model'})")
        report(conn, run_id, execute(conn, run_id, refund_agent, crash_at=args.crash_at))


def resume(run_id: str, crash_at: int | None = None, offset_days: float = 0.0) -> None:
    with connect() as conn:
        print(f"resuming {run_id}: replaying the journal from step 1")
        report(conn, run_id, execute(conn, run_id, refund_agent, crash_at=crash_at, clock_offset_days=offset_days))


def raise_event(run_id: str, approved: bool, crash_at: int | None = None) -> None:
    with connect() as conn:
        cursor = conn.execute(
            "INSERT INTO events (run_id, name, payload) SELECT ?, 'approval', ? "
            "WHERE NOT EXISTS (SELECT 1 FROM events WHERE run_id = ? AND name = 'approval')",
            (run_id, json.dumps({"approved": approved, "by": "support-lead"}), run_id),
        )
        conn.commit()
        if cursor.rowcount == 0:
            first = json.loads(conn.execute("SELECT payload FROM events WHERE run_id = ? AND name = 'approval'",
                                            (run_id,)).fetchone()["payload"])
            print(f"{run_id} was already {'approved' if first['approved'] else 'rejected'} by {first['by']}: nothing changed")
            return
    print(f"event 'approval' raised for {run_id}: approved={approved}")
    resume(run_id, crash_at=crash_at)


def review(run_id: str) -> None:
    with connect() as conn:
        row = conn.execute("SELECT status, input FROM runs WHERE run_id = ?", (run_id,)).fetchone()
        call = pending_refund(conn, run_id) if row else None
        tasks = handoffs(conn, run_id)
        if tasks:
            for task in tasks:
                print("\n".join(render_handoff(run_id, task)))
            return
        if row is None or row["status"] != "waiting" or call is None:
            print(f"{run_id} isn't waiting for an approval")
            return
        due = conn.execute("SELECT MAX(due_at) AS due_at FROM timers WHERE run_id = ?", (run_id,)).fetchone()["due_at"]
    left = (datetime.fromisoformat(due) - utc_now()).total_seconds() / 86400
    card = approval_request(run_id, json.loads(row["input"])["ticket"], call, left)
    print("\n".join(render_approval(card)))
    print(f"  next: uv run durable.py approve {run_id}   (or reject {run_id})")


def tick(offset_days: float) -> None:
    now = utc_now(offset_days)
    with connect() as conn:
        rows = conn.execute(
            "SELECT DISTINCT r.run_id FROM runs r JOIN timers t ON t.run_id = r.run_id "
            "WHERE r.status = 'waiting' AND t.due_at <= ?",
            (now.isoformat(),),
        ).fetchall()
    print(f"tick (pretending {offset_days:g} day{'' if offset_days == 1 else 's'} passed): {len(rows)} expired timer(s)")
    for row in rows:
        resume(row["run_id"], offset_days=offset_days)


def report(conn, run_id: str, outcome: str) -> None:  # type: ignore[no-untyped-def]
    row = conn.execute("SELECT status, output, waiting_on FROM runs WHERE run_id = ?", (run_id,)).fetchone()
    if outcome == "waiting":
        print(f"run {run_id} PARKED waiting for '{row['waiting_on']}'. The process can exit; nothing is lost.")
        print(f"  customer sees: {customer_message('waiting', row['waiting_on'])}")
        print(f"  next: uv run durable.py review {run_id}, then approve {run_id}   (or reject, or tick --pretend-days 4)")
    else:
        print(f"run {run_id} {row['status'].upper()}: {json.loads(row['output'])}")
        if handoffs(conn, run_id):
            print(f"  needs a person: uv run durable.py review {run_id}")


def status(run_id: str | None) -> None:
    with connect() as conn:
        if run_id:
            print(f"journal for {run_id}:")
            print("\n".join(describe_journal(conn, run_id)))
            return
        print("runs:")
        for row in conn.execute(
            "SELECT r.run_id, r.status, r.waiting_on, MAX(t.due_at) AS due_at FROM runs r "
            "LEFT JOIN timers t ON t.run_id = r.run_id GROUP BY r.run_id ORDER BY r.updated_at"
        ):
            waiting = ""
            if row["status"] == "waiting" and row["due_at"]:
                left = (datetime.fromisoformat(row["due_at"]) - utc_now()).total_seconds() / 86400
                waiting = f"on {row['waiting_on']}, deadline in {left:.1f} days"
            print(f"  {row['run_id']:<8} {row['status']:<10} {waiting}".rstrip())


def ledger() -> None:
    with connect() as conn:
        rows = conn.execute("SELECT * FROM ledger ORDER BY created_at").fetchall()
    print(f"side-effect ledger ({len(rows)} rows):")
    for row in rows:
        print(f"  {row['idempotency_key']:<22} {row['action']:<7} {row['detail']}")


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = parser.add_subparsers(dest="command", required=True)

    run_cmd = sub.add_parser("run")
    run_cmd.add_argument("--ticket", default=DEFAULT_TICKET)
    run_cmd.add_argument("--crash-at", type=int, default=None, help="hard-crash after step N runs, before it is journaled")
    run_cmd.add_argument("--flaky", action="store_true", help="the model returns 529 overloaded twice per turn")
    run_cmd.add_argument("--run-id", default=None, help="pick the id yourself (handy when recording)")
    run_cmd.add_argument("--live", action="store_true", help="Claude drives the agent (needs ANTHROPIC_API_KEY)")
    run_cmd.add_argument("--email-down", action="store_true", help="the mail service fails every try")

    resume_cmd = sub.add_parser("resume")
    resume_cmd.add_argument("run_id")
    resume_cmd.add_argument("--crash-at", type=int, default=None)
    resume_cmd.add_argument("--email-down", action="store_true")

    for name in ("approve", "reject"):
        event_cmd = sub.add_parser(name)
        event_cmd.add_argument("run_id")
        event_cmd.add_argument("--crash-at", type=int, default=None)
        event_cmd.add_argument("--email-down", action="store_true")

    tick_cmd = sub.add_parser("tick")
    tick_cmd.add_argument("--pretend-days", type=float, default=0.0)

    sub.add_parser("review").add_argument("run_id")
    sub.add_parser("status").add_argument("run_id", nargs="?")
    sub.add_parser("ledger")
    sub.add_parser("reset")

    load_dotenv(Path(__file__).resolve().parents[2] / ".env")
    args = parser.parse_args()
    agent.EMAIL_DOWN = getattr(args, "email_down", False)
    if args.command == "run":
        start(args)
    elif args.command == "resume":
        resume(args.run_id, crash_at=args.crash_at)
    elif args.command in ("approve", "reject"):
        raise_event(args.run_id, approved=args.command == "approve", crash_at=args.crash_at)
    elif args.command == "tick":
        tick(args.pretend_days)
    elif args.command == "review":
        review(args.run_id)
    elif args.command == "status":
        status(args.run_id)
    elif args.command == "ledger":
        ledger()
    elif args.command == "reset":
        DB_PATH.unlink(missing_ok=True)
        print("database deleted")


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    main()
