from __future__ import annotations

import hashlib
import json
from pathlib import Path

import building_on  # noqa: F401
from agent import ORDERS

INVENTORY = Path(__file__).resolve().parents[1] / "inventory.json"


class AuditLog:
    def __init__(self) -> None:
        self.entries: list[tuple[str, str]] = []

    def add(self, agent: str, user: str, event: str) -> None:
        line = f"{len(self.entries) + 1}|{agent}|{user}|{event}"
        previous = self.entries[-1][1] if self.entries else "start"
        self.entries.append((line, hashlib.sha256(f"{previous}|{line}".encode()).hexdigest()))

    def verify(self) -> int:
        previous = "start"
        for n, (line, digest) in enumerate(self.entries, start=1):
            if hashlib.sha256(f"{previous}|{line}".encode()).hexdigest() != digest:
                return n
            previous = digest
        return 0


EDITS = [("ask:", "allow:", "'ask' → 'allow', as if no approval had been needed"),
         ("allow:", "ask:", "'allow' → 'ask', as if a person had approved it"),
         ("deny:", "allow:", "'deny' → 'allow', as if the agent had been allowed to act")]


def tamper_with_refund_decision(log: AuditLog) -> tuple[int, str]:
    refund = next(i for i, (line, _) in enumerate(log.entries) if "refund(" in line)
    line, digest = log.entries[refund + 1]
    for old, new, why in EDITS:
        if f" {old}" in line:
            log.entries[refund + 1] = (line.replace(f" {old}", f" {new}", 1), digest)
            return refund + 2, why
    raise ValueError(f"no decision to edit in: {line}")


def inventory() -> list[dict]:
    return json.loads(INVENTORY.read_text(encoding="utf-8"))["agents"]


def autonomy_guard(level: str, limit: float):
    def guard(tool: str, arg: str):
        if tool != "refund":
            return None
        if level == "suggest":
            return "deny", "autonomy is suggest: drafted for a person to send"
        if level == "act" and ORDERS[int(arg)]["total"] <= limit:
            return "allow", f"autonomy is act: under the ${limit:.2f} limit"
        return None
    return guard
