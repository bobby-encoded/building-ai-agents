from __future__ import annotations

from dataclasses import dataclass


@dataclass
class Candidate:
    name: str
    per_week: int
    minutes: int
    wrong_cost: int
    reversible: bool
    data_ready: bool
    baseline: bool
    owner: str

    def tenths_of_hours(self) -> int:
        return (self.per_week * self.minutes * 10 + 30) // 60

    def hours(self) -> str:
        t = self.tenths_of_hours()
        return f"{t // 10}.{t % 10}"


CANDIDATES = [
    Candidate("\"Where is my order?\" replies", 400, 3, 1, True, True, True, "support lead"),
    Candidate("Refunds for damaged items", 60, 8, 4, False, True, True, "support lead"),
    Candidate("Linen care questions", 80, 4, 1, True, True, False, "support lead"),
    Candidate("Matching supplier invoices", 25, 20, 3, True, False, False, ""),
    Candidate("Product descriptions", 10, 30, 2, True, True, True, "marketing"),
    Candidate("Approving suspicious orders", 15, 10, 5, False, True, True, "finance"),
]


def verdict(c: Candidate) -> str:
    missing = [what for what, ok in (("no owner", c.owner), ("data not reachable", c.data_ready),
                                     ("no baseline", c.baseline)) if not ok]
    if missing:
        return "not yet: " + ", ".join(missing)
    if c.wrong_cost >= 5:
        return "not first: a wrong answer costs too much"
    if c.wrong_cost >= 4 or not c.reversible:
        return "later, with a person approving each action"
    return "ready"


def ranked() -> list[tuple[Candidate, str]]:
    rows = [(c, verdict(c)) for c in CANDIDATES]
    ready = sorted((r for r in rows if r[1] == "ready"), key=lambda r: -r[0].tenths_of_hours())
    if ready:
        rows[rows.index(ready[0])] = (ready[0][0], "start here")
    order = {"start here": 0, "ready": 1}
    return sorted(rows, key=lambda r: (order.get(r[1], 2 if r[1].startswith("later") else 3), -r[0].tenths_of_hours()))
