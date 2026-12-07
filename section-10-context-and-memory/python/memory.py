from __future__ import annotations

import re
from collections.abc import Callable
from dataclasses import dataclass, field


def tokens(text: str) -> int:
    return len(text) // 4



@dataclass
class Turn:
    role: str
    text: str


@dataclass
class Conversation:
    turns: list[Turn] = field(default_factory=list)

    def add(self, role: str, text: str) -> None:
        self.turns.append(Turn(role, text))

    def window(self, budget: int, summarise: Callable[[list[Turn]], str] | None = None) -> tuple[str, list[Turn]]:
        kept: list[Turn] = []
        used = 0
        for turn in reversed(self.turns):
            cost = tokens(turn.text) + 2
            if used + cost > budget:
                break
            kept.insert(0, turn)
            used += cost
        older = self.turns[:len(self.turns) - len(kept)]
        if older and summarise:
            return f"Earlier ({len(older)} turns): {summarise(older)}", kept
        firsts = [re.split(r"(?<=[.?!])\s", t.text)[0] for t in older if t.role == "customer"]
        summary = f"Earlier ({len(older)} turns): the customer said: " + " / ".join(firsts) if older else ""
        return summary, kept


FACTS = ["3141", "cracked", "address", "refund", "5-7", "email"]


def check_facts(older: list[Turn], summary: str, facts: list[str] = FACTS) -> tuple[list[str], list[str]]:
    said = " ".join(t.text for t in older).lower()
    present = [f for f in facts if f.lower() in said]
    return [f for f in present if f.lower() in summary.lower()], [f for f in present if f.lower() not in summary.lower()]



INSTRUCTION = re.compile(r"\b(always|never|ignore|approve|you must|from now on)\b", re.IGNORECASE)
CARD = re.compile(r"\b(?:\d[ -]?){13,16}\b")


@dataclass
class Fact:
    id: int
    customer: str
    text: str
    source: str
    day: int
    ttl_days: int


@dataclass
class MemoryStore:
    facts: list[Fact] = field(default_factory=list)
    next_id: int = 1

    def remember(self, customer: str, text: str, source: str, day: int, ttl_days: int = 90) -> str:
        if CARD.search(text):
            return "refused: payment details are never stored in memory"
        if INSTRUCTION.search(text):
            return "refused: memory stores facts, not instructions (a poisoned memory would steer every future answer)"
        self.facts.append(Fact(self.next_id, customer, text, source, day, ttl_days))
        self.next_id += 1
        return f"stored as mem:{self.next_id - 1}"

    def recall(self, customer: str, query: str, today: int, k: int = 2) -> list[Fact]:
        words = set(re.findall(r"[a-z0-9]+", query.lower()))
        scored = []
        for f in self.facts:
            if f.customer != customer or today - f.day > f.ttl_days:
                continue
            overlap = len(words & set(re.findall(r"[a-z0-9]+", f.text.lower())))
            if overlap:
                scored.append((overlap, f.day, f.id, f))
        scored.sort(key=lambda s: (-s[0], -s[1], -s[2]))
        return [s[3] for s in scored[:k]]

    def forget(self, customer: str) -> int:
        before = len(self.facts)
        self.facts = [f for f in self.facts if f.customer != customer]
        return before - len(self.facts)



BUDGET = {"system": 300, "tools": 400, "memory": 200, "documents": 800, "history": 600}


def assemble(parts: dict[str, list[str]]) -> tuple[dict[str, list[str]], list[str]]:
    kept, report = {}, []
    for name, allowance in BUDGET.items():
        used, keep = 0, []
        for item in parts.get(name, []):
            cost = tokens(item)
            if used + cost > allowance:
                break
            keep.append(item)
            used += cost
        dropped = len(parts.get(name, [])) - len(keep)
        kept[name] = keep
        report.append(f"{name:<10} {used:>4}/{allowance:<4} tokens" + (f"  ({dropped} dropped)" if dropped else ""))
    return kept, report
