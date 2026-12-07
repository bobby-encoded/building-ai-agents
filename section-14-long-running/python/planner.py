from __future__ import annotations

from dataclasses import dataclass, field

import building_on  # noqa: F401
from agent import ORDERS

WEEK = {3141: ("Ceramic pour-over set", ORDERS[3141]["total"]), 4001: ("Stoneware mug", 18.00),
        4002: ("Oak serving board", 42.00)}
ALTERNATIVES = {"payments_api": ("total the refunds", "refund_ledger_export")}


@dataclass
class Step:
    what: str
    tool: str


class ToolDown(Exception):
    pass


@dataclass
class Run:
    lines: list[str] = field(default_factory=list)
    results: dict[str, str] = field(default_factory=dict)
    replans: int = 0
    finished: bool = False


def first_plan() -> list[Step]:
    return [Step("find damaged orders", "orders_search"), Step("total the refunds", "payments_api"),
            Step("draft the supplier email", "draft_email"), Step("save the report", "save_report")]


def show(plan: list[Step]) -> str:
    return " · ".join(f"{i} {s.what} ({s.tool})" for i, s in enumerate(plan, start=1))


def execute(step: Step, results: dict[str, str], down: set[str]) -> str:
    if step.tool in down:
        raise ToolDown(f"{step.tool}: not responding")
    if step.tool == "orders_search":
        return f"{len(WEEK)} damaged orders: " + ", ".join(str(n) for n in WEEK)
    if step.tool in ("payments_api", "refund_ledger_export"):
        source = "payments API" if step.tool == "payments_api" else "the ledger export"
        return f"refunds total ${sum(total for _, total in WEEK.values()):.2f} (from {source})"
    if step.tool == "draft_email":
        return f"draft: {len(WEEK)} items arrived damaged this week, " + results["total the refunds"].split(" (")[0]
    return "saved as week-48-damaged-goods.md"


def run(replanning: bool, down: set[str]) -> Run:
    out, plan, i = Run(), first_plan(), 0
    out.lines.append(f"plan v1   {show(plan)}")
    while i < len(plan):
        step = plan[i]
        try:
            out.results[step.what] = execute(step, out.results, down)
            out.lines.append(f"step {i + 1}    ✓ {out.results[step.what]}")
            i += 1
        except ToolDown as error:
            out.lines.append(f"step {i + 1}    ✗ {error}")
            alternative = ALTERNATIVES.get(step.tool) if replanning else None
            if not replanning:
                out.lines.append(f"result    the job failed at step {i + 1}; the steps after it never ran")
                return out
            if alternative is None or out.replans >= 2:
                done = ", ".join(f"{n}" for n in range(1, i + 1))
                out.lines.append(f"replan    no alternative for {step.tool}: stop")
                out.lines.append(f"result    handed to a person, with steps {done} done and their results attached")
                return out
            plan[i] = Step(*alternative)
            out.replans += 1
            kept = "step 1" if i == 1 else f"steps 1-{i}"
            out.lines.append(f"replan    keep {kept}; step {i + 1} now uses {plan[i].tool}")
            out.lines.append(f"plan v{out.replans + 1}   {show(plan)}")
    out.finished = True
    out.lines.append(f"result    done, after {out.replans} replan{'' if out.replans == 1 else 's'}")
    return out
