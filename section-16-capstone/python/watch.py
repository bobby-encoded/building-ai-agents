from __future__ import annotations

import json
import sys
import time
from pathlib import Path

from config import BUDGET, DATA, read_jsonl
from evals import p95
from identity import CUSTOMER_SCOPES
from knowledge import build
from store import run_number
from wiring import open_desk


def day_one():
    desk, idp = open_desk()
    expires = int(time.time()) + 15 * 60
    for t in read_jsonl("day-one.jsonl"):
        desk.ticket(idp.issue(t["customer"], CUSTOMER_SCOPES, expires), t["ticket"])
    return desk


def spot_check_line(checks: list[dict], watch: dict) -> tuple[str, str, str, bool | None]:
    days, need = watch["spot_check_days"], watch["spot_check_min_checks"]
    latest = max(c["day"] for c in checks)
    week = [c for c in checks if c["day"] > latest - days]
    ok = sum(c["ok"] for c in week)
    alert = None if len(week) < need else ok / len(week) < watch["spot_check_min"]
    return ("spot-checked replies", f"{ok} of {len(week)} ok, {ok / len(week):.0%}",
            f"alert under {watch['spot_check_min']:.0%}, {days} days", alert)


PAYMENT_TROUBLE = {"payment_unknown": "payment unknown", "payment_failed": "payment failed"}


def handoffs(events: list[dict]) -> dict[str, set[int]]:
    why: dict[str, set[int]] = {}
    for e in events:
        if e["type"] == "done" and e["handoff"]:
            why.setdefault(e["handoff"], set()).add(e["run_id"])
        elif e["type"] in PAYMENT_TROUBLE:
            why.setdefault(f"{PAYMENT_TROUBLE[e['type']]}: {e['why']}", set()).add(e["run_id"])
    return why


def report(events: list[dict], waiting: int, unsettled: int, intact: bool,
           checks: list[dict]) -> list[tuple[str, str, str, bool | None]]:
    done = [e for e in events if e["type"] == "done"]
    n = len(done)
    runs_with = lambda test: len({e["run_id"] for e in events if test(e)})  # noqa: E731
    handed = len(set().union(*handoffs(events).values()))
    off_topic = runs_with(lambda e: e["type"] == "input" and e.get("rule") == "off-topic")
    blocked = runs_with(lambda e: e["type"] == "tool" and e.get("decision") == "deny")
    screened = runs_with(lambda e: e["type"] in ("data_screen",) or (e["type"] == "input" and e.get("rule") == "injection screen"))
    cost = sum(e["cost_usd"] for e in done) / n
    slow = p95([e["seconds"] for e in done])
    how = "estimated" if any(e["estimated"] for e in done) else "measured"
    w, share = BUDGET["watch"], lambda k: f"{k} of {n}, {k / n:.0%}"  # noqa: E731
    return [
        ("cost per ticket", f"${cost:.6f} {how}", f"budget ${BUDGET['cost_per_ticket_usd']}", cost > BUDGET["cost_per_ticket_usd"]),
        ("p95 reply time", f"{slow:.1f} s {how}", f"budget {BUDGET['p95_seconds']:.1f} s", slow > BUDGET["p95_seconds"]),
        ("handed to a person", share(handed), f"alert over {w['handed_to_a_person_max']:.0%}", handed / n > w["handed_to_a_person_max"]),
        ("off-topic replies", share(off_topic), f"alert over {w['off_topic_max']:.0%}", off_topic / n > w["off_topic_max"]),
        ("actions blocked", share(blocked), "read each one", False),
        ("injections screened", share(screened), "read each one", False),
        ("approvals waiting", str(waiting), f"alert over {w['approvals_waiting_max']}", waiting > w["approvals_waiting_max"]),
        ("payments unsettled", str(unsettled), f"alert over {w['payments_unsettled_max']}",
         unsettled > w["payments_unsettled_max"]),
        ("audit chain", "intact" if intact else "BROKEN", "alert if broken", not intact),
        spot_check_line(checks, w),
    ]


def promote_checks(checks: list[dict], path: Path = DATA / "golden-live.jsonl") -> list[dict]:
    live = read_jsonl(path.name) if path.exists() else []
    new, waiting = build("feedback").promote(checks, read_jsonl("golden.jsonl") + live)
    with path.open("a", encoding="utf-8") as file:
        for case in new:
            file.write(json.dumps(case, ensure_ascii=False, separators=(",", ":")) + "\n")
    print(f"\nPromoted {len(new)} spot check{'' if len(new) == 1 else 's'} to data/{path.name}"
          + "".join(f"\n  {c['id']}  {c['ticket']}  expects {json.dumps(c['expect'], separators=(',', ':'))}" for c in new))
    for check in waiting:
        print(f"  {check['run']} waits for a person to write what the right reply is (\"expect\" in spot-checks.jsonl)")
    return new


def main() -> None:
    desk = day_one()
    events = desk.audit.events()
    checks = read_jsonl("spot-checks.jsonl")
    lines = report(events, len(desk.store.waiting()), len(desk.store.unsettled()), desk.audit.verify() == 0, checks)
    done = [e for e in events if e["type"] == "done"]
    print(f"Day one · {desk.agent_id} · {len(done)} tickets read from the audit log ({len(events)} events)\n")
    for what, measured, threshold, alert in lines:
        status = "too few to judge" if alert is None else "ALERT" if alert else "ok"
        print(f"  {what:<22} {measured:<24} {threshold:<26} {status}")
    reasons = handoffs(events)
    if reasons:
        print("\nWhy tickets went to a person:")
        for why, runs in reasons.items():
            print(f"  {len(runs)}  {why}")
    tickets = {r["id"]: r["ticket"] for r in desk.store.all_runs()}
    wrong = [c for c in checks if not c["ok"]]
    if wrong:
        print("\nWrong replies a person found (watch.py --promote turns each one into a gate case):")
        for c in wrong:
            joined = "" if tickets.get(run_number(c["run"])) == c["ticket"] else "  (run id doesn't match this log)"
            print(f"  {c['run']}  {c['ticket']}  {c['note']}{joined}")
    if "--promote" in sys.argv:
        promote_checks(checks)
    alerts = [what for what, _, _, alert in lines if alert]
    print(f"\n{len(alerts)} alert{'' if len(alerts) == 1 else 's'}" + (f": {', '.join(alerts)}" if alerts else ""))
    sys.exit(1 if alerts else 0)


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    main()
