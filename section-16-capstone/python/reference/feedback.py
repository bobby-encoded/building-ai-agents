from __future__ import annotations

from guardrails import redact


def promote(checks: list[dict], cases: list[dict]) -> tuple[list[dict], list[dict]]:
    known = {c["ticket"] for c in cases}
    new, waiting = [], []
    for check in checks:
        if check["ok"]:
            continue
        if "expect" not in check:
            waiting.append(check)
            continue
        ticket, _ = redact(check["ticket"])
        if ticket in known:
            continue
        known.add(ticket)
        new.append({"id": f"live-{check['run']}", "customer": check["customer"], "ticket": ticket,
                    "expect": check["expect"], "source": f"spot check, day {check['day']}: {check['note']}"})
    return new, waiting
