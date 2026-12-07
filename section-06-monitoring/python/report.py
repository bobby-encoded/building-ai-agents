from __future__ import annotations

from desk import Ticket

COST_BUDGET = 0.01
TIME_BUDGET = 8.0
HANDOFF_ALERT = 30
SPOT_CHECK_ALERT = 90
SPOT_CHECK_MINIMUM = 20
SPOT_CHECKS = [True, True, False, True, True]


def percent(part: int, whole: int) -> int:
    return (part * 200 + whole) // (2 * whole) if whole else 0


def p95(values: list[float]) -> float:
    ordered = sorted(values)
    return ordered[max(0, -(-95 * len(ordered) // 100) - 1)]


def report(tickets: list[Ticket], spot_checks: list[bool] = SPOT_CHECKS) -> list[str]:
    n = len(tickets)
    per_ticket = sum(t.cost for t in tickets) / n
    slow = p95([t.seconds for t in tickets])
    handed = sum(t.handed_over for t in tickets)
    refunds = [r for t in tickets for r in t.refunds]
    refunded = sum(float(r.split("amount=")[1]) for r in refunds)
    good = sum(spot_checks)

    def line(name: str, value: str, rule: str, verdict: str) -> str:
        return f"  {name:<22}{value:<24}{rule:<22}{verdict}".rstrip()

    return [
        line("tickets", str(n), "", ""),
        line("cost per ticket", f"${per_ticket:.6f}", f"budget ${COST_BUDGET}", "ok" if per_ticket <= COST_BUDGET else "OVER"),
        line("p95 reply time", f"{slow:.1f} s", f"budget {TIME_BUDGET} s", "ok" if slow <= TIME_BUDGET else "OVER"),
        line("handed to a person", f"{handed} of {n}, {percent(handed, n)}%", f"alert over {HANDOFF_ALERT}%",
             "ALERT" if percent(handed, n) > HANDOFF_ALERT else "ok"),
        line("refunds issued", f"{len(refunds)}, ${refunded:.2f}", "read each one", ""),
        line("spot-checked replies", f"{good} of {len(spot_checks)} ok, {percent(good, len(spot_checks))}%",
             f"alert under {SPOT_CHECK_ALERT}%",
             "too few to judge" if len(spot_checks) < SPOT_CHECK_MINIMUM
             else ("ALERT" if percent(good, len(spot_checks)) < SPOT_CHECK_ALERT else "ok")),
    ]
