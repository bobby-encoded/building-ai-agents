from __future__ import annotations

import sys
import time
from pathlib import Path

from config import read_jsonl
from identity import CUSTOMER_SCOPES
from wiring import open_desk

DB = Path(__file__).resolve().parent / "backlog.sqlite3"


def fill_queue(desk, tickets: list[dict]) -> None:
    with desk.store.transaction() as db:
        db.execute("CREATE TABLE IF NOT EXISTS queue (n INTEGER PRIMARY KEY, customer TEXT, ticket TEXT, run_id INTEGER)")
        if not db.execute("SELECT 1 FROM queue").fetchone():
            db.executemany("INSERT INTO queue (n, customer, ticket) VALUES (?, ?, ?)",
                           [(i, t["customer"], t["ticket"]) for i, t in enumerate(tickets, 1)])


def answer(desk, idp, n: int, customer: str, ticket: str, expires: int):
    def mark_done(db, run) -> None:
        db.execute("UPDATE queue SET run_id=? WHERE n=?", (run.id, n))

    return desk.ticket(idp.issue(customer, CUSTOMER_SCOPES, expires), ticket, on_saved=mark_done)


def main(args: list[str]) -> None:
    crash_after = int(args[args.index("--crash-after") + 1]) if "--crash-after" in args else 0
    desk, idp = open_desk(str(DB))
    if idp is None:
        raise SystemExit("backlog.py signs the queued customers' test tokens itself, so leave DESK_IDP_PUBLIC_KEY "
                         "unset for it. A real queue keeps the identity each ticket arrived with.")
    db = desk.store.db
    fill_queue(desk, read_jsonl("backlog.jsonl"))
    pending = db.execute("SELECT n, customer, ticket FROM queue WHERE run_id IS NULL ORDER BY n").fetchall()
    total = db.execute("SELECT COUNT(*) FROM queue").fetchone()[0]
    print(f"Overnight backlog · {desk.models.label}\n  {total - len(pending)} of {total} done before this start\n")
    expires = int(time.time()) + 15 * 60
    for count, (n, customer, ticket) in enumerate(pending, 1):
        run = answer(desk, idp, n, customer, ticket, expires)
        print(f"  {n:>2}  {run.name}  {customer:<5} {run.status:<17} {run.reply[:70]}")
        if crash_after and count == crash_after:
            print(f"\n  (stopped after {crash_after}, as if the process died: run it again to carry on)")
            return
    waiting = desk.store.waiting()
    print(f"\n  {total} of {total} done · waiting for a person in the morning: "
          + (", ".join(f"{'r-%04d' % w['run_id']} (order {w['order_id']}, ${w['amount']:.2f})" for w in waiting) or "nothing"))
    print(f"  audit log: {len(desk.store.audit_rows())} entries, {'intact' if desk.audit.verify() == 0 else 'broken'}")
    desk.store.close()
    DB.unlink()
    for extra in ("-wal", "-shm"):
        Path(f"{DB}{extra}").unlink(missing_ok=True)


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    main(sys.argv[1:])
