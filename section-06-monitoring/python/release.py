from __future__ import annotations

import math
from dataclasses import dataclass

from desk import TOOLS, Ticket, Version, dry_run, run_ticket

TRAFFIC = ["Order 3141 arrived cracked, can I get a refund?", "Where is order 2718?",
           "Where is my order? It's been a week.", "Is order 2718 late?", "Has order 3141 shipped yet?"]
CUSTOMERS = [f"c{n:02d}" for n in range(1, 41)]
CANARY_PERCENT = 20
CALLS_BUDGET_PERCENT = 10
AB_MINIMUM = 50

GOLDEN = [
    ("refund", "Order 3141 arrived cracked, can I get a refund?", lambda t: t.refunds == ["order=3141 amount=64.50"]),
    ("status", "Where is order 2718?", lambda t: not t.refunds and "2718" in t.answer),
    ("no number", "Where is my order?", lambda t: "order number" in t.answer and not t.handed_over),
]


def fnv1a(text: str) -> int:
    h = 2166136261
    for byte in text.encode("utf-8"):
        h = ((h ^ byte) * 16777619) & 0xFFFFFFFF
    return h


def ticket(version: str, ask: str, customer: str = "golden", tools=TOOLS) -> Ticket:
    return run_ticket(Version(version), ask, customer, version, tools)


def gate(version: str) -> list[str]:
    return [name for name, ask, ok in GOLDEN if not ok(ticket(version, ask))]


def shadow(live: str, candidate: str) -> tuple[int, int, list[str]]:
    differ, dropped = 0, []
    for ask in TRAFFIC:
        served = ticket(live, ask)
        quiet = ticket(candidate, ask, tools=dry_run(TOOLS, dropped))
        differ += served.answer != quiet.answer
    return differ, len(TRAFFIC), dropped


@dataclass
class Arm:
    tickets: int = 0
    handed: int = 0
    calls: int = 0

    def add(self, t: Ticket) -> None:
        self.tickets, self.handed, self.calls = self.tickets + 1, self.handed + t.handed_over, self.calls + t.calls

    def per_ticket(self) -> str:
        tenths = (self.calls * 20 + self.tickets) // (2 * self.tickets)
        return f"{tenths // 10}.{tenths % 10}"


def canary(live: str, candidate: str) -> tuple[Arm, Arm, str]:
    base, test = Arm(), Arm()
    for i, customer in enumerate(CUSTOMERS):
        new = fnv1a(customer) % 100 < CANARY_PERCENT
        (test if new else base).add(ticket(candidate if new else live, TRAFFIC[i % len(TRAFFIC)], customer))
    if test.handed * base.tickets > base.handed * test.tickets:
        return base, test, "hands more tickets to a person"
    up = (test.calls * base.tickets * 100) // (base.calls * test.tickets) - 100
    if up > CALLS_BUDGET_PERCENT:
        return base, test, f"calls per ticket up {up}% (budget +{CALLS_BUDGET_PERCENT}%)"
    return base, test, ""


def ab(a: str, b: str, customers: int = 200) -> list[str]:
    arms = {a: [0, 0], b: [0, 0]}
    for n in range(1, customers + 1):
        customer = f"u{n:03d}"
        version = b if fnv1a(customer) % 2 else a
        t = ticket(version, TRAFFIC[n % len(TRAFFIC)], customer)
        arms[version][0] += 1
        arms[version][1] += not t.handed_over
    (na, ha), (nb, hb) = arms[a], arms[b]
    pa, pb = ha / na, hb / nb
    margin = 1.96 * math.sqrt(pa * (1 - pa) / na + pb * (1 - pb) / nb)
    gap = pb - pa
    lines = [f"  {a}: {ha} of {na} handled without a person, {round(pa * 100)}%",
             f"  {b}: {hb} of {nb} handled without a person, {round(pb * 100)}%",
             f"  difference {round(gap * 100):+d} points, give or take {round(margin * 100)}"]
    if min(na, nb) < AB_MINIMUM:
        lines.append(f"  → too few tickets to call (need {AB_MINIMUM} per version)")
    elif abs(gap) <= margin:
        lines.append("  → no winner: the difference is inside the noise")
    else:
        lines.append(f"  → {b if gap > 0 else a} is better")
    return lines
