from __future__ import annotations

import json
import os

import payments
from config import DATA
from desk import Desk
from guardrails import KILL_SWITCH, kill_switch_on
from store import run_name

PAGE = DATA.parent / "page" / "index.html"
NEWEST = 30
EDITED = " (edited)"


def report(desk: Desk) -> dict:
    rows = desk.store.all_runs()
    broken = desk.audit.verify()
    return {
        "agent": desk.agent_id,
        "model": desk.models.label,
        "runs": [described(row) for row in reversed(rows[-NEWEST:])],
        "for_a_person": [described(row) for row in reversed(rows) if row["handoff"]],
        "waiting": [asked_for(row) for row in desk.store.waiting()],
        "unsettled": [asked_for(row) for row in desk.store.unsettled()],
        "refunds": [{"order": r["order_id"], "amount": r["amount"], "approver": r["approver"],
                     "key": r["idempotency_key"]} for r in desk.store.refunds()],
        "audit": {"records": len(desk.store.audit_rows()), "broken_at": broken or None},
        "provider": payments.PROVIDER.answer,
        "paused": kill_switch_on(),
    }


def described(row) -> dict:
    return {"run": run_name(row["id"]), "customer": row["customer"], "ticket": row["ticket"], "status": row["status"],
            "reply": row["reply"], "handoff": row["handoff"], "cost": row["cost"], "events": json.loads(row["events"])}


def asked_for(row) -> dict:
    return {"run": run_name(row["run_id"]), "customer": row["customer"], "order": row["order_id"], "amount": row["amount"]}


def pause(on: bool) -> None:
    os.environ[KILL_SWITCH] = "1" if on else ""


def edit_first_record(desk: Desk, on: bool) -> None:
    with desk.store.transaction() as db:
        db.execute("UPDATE audit SET customer = replace(customer, ?, '') || ? WHERE seq = 1", (EDITED, EDITED if on else ""))
