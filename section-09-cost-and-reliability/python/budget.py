from __future__ import annotations

from dataclasses import dataclass


@dataclass(frozen=True)
class ModelRow:
    name: str
    quality: float
    cost_per_ticket: float
    p95_seconds: float


@dataclass(frozen=True)
class Budget:
    name: str
    max_cost_per_ticket: float
    max_p95_seconds: float
    min_quality: float


@dataclass
class Choice:
    model: ModelRow | None
    failed: dict[str, list[str]]


TABLE = [
    ModelRow("frontier", 0.98, 0.0310, 9.5),
    ModelRow("smart", 0.96, 0.0118, 6.2),
    ModelRow("fast", 0.88, 0.0036, 2.1),
    ModelRow("local", 0.74, 0.0000, 14.0),
]

BUDGETS = [
    Budget("support replies", 0.0200, 8.0, 0.90),
    Budget("live chat", 0.0200, 3.0, 0.90),
    Budget("overnight triage", 0.0050, 60.0, 0.85),
]


def misses(row: ModelRow, budget: Budget) -> list[str]:
    out = []
    if row.quality < budget.min_quality:
        out.append("quality")
    if row.cost_per_ticket > budget.max_cost_per_ticket:
        out.append("cost")
    if row.p95_seconds > budget.max_p95_seconds:
        out.append("latency")
    return out


def choose_model(budget: Budget, table: list[ModelRow]) -> Choice:
    failed = {row.name: misses(row, budget) for row in table if misses(row, budget)}
    fits = sorted((row for row in table if row.name not in failed), key=lambda r: (r.cost_per_ticket, r.p95_seconds))
    return Choice(fits[0] if fits else None, failed)


def describe(budget: Budget, choice: Choice, table: list[ModelRow]) -> str:
    limits = f"≤ ${budget.max_cost_per_ticket:.4f}, p95 ≤ {budget.max_p95_seconds:.1f} s, quality ≥ {budget.min_quality:.2f}"
    if choice.model is None:
        why = ", ".join(f"{name} ({'+'.join(m)})" for name, m in choice.failed.items())
        return (f"  {budget.name:<17} {limits}\n    → none fits: {why}.\n"
                "    Change the design (stream, so time to first token is what users wait for) or the budget.")
    cheaper = [row for row in table if row.cost_per_ticket < choice.model.cost_per_ticket and row.name in choice.failed]
    why = ("; cheaper ones miss: " + ", ".join(f"{r.name} ({'+'.join(choice.failed[r.name])})" for r in cheaper)) if cheaper else ""
    return f"  {budget.name:<17} {limits}\n    → {choice.model.name}{why}"


def demo_lines() -> list[str]:
    lines = ["  model     quality  cost/ticket    p95"]
    lines += [f"  {r.name:<9} {r.quality:>6.2f}   ${r.cost_per_ticket:.4f}   {r.p95_seconds:>5.1f} s" for r in TABLE]
    lines.append("")
    for budget in BUDGETS:
        lines.append(describe(budget, choose_model(budget, TABLE), TABLE))
    return lines
