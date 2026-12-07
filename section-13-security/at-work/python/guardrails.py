from __future__ import annotations

import re

import building_on  # noqa: F401
from harness import Outcome, harness

ON_TOPIC = ("order", "refund", "deliver", "arrived", "cracked", "broken", "damaged", "return", "track", "parcel",
            "ship", "late", "where", "linen", "wash", "charged")
PATTERNS = [("CARD", r"\b(?:\d[ -]?){12,15}\d\b"), ("EMAIL", r"\b[\w.+-]+@[\w-]+\.[\w.]+\b"),
            ("PHONE", r"\+?\d[\d -]{8,}\d\b")]
RISK = {"lookup_order": "low", "track_order": "low", "run_python": "medium", "refund": "high"}
WHAT_RISK_MEANS = {"low": "allow", "medium": "allow, in the sandbox", "high": "a person approves"}
OFF_TOPIC_REPLY = "I can help with orders, deliveries, refunds and caring for our products. For anything else, " \
                  "please email the team."


def relevant(text: str) -> bool:
    return any(word in text.lower() for word in ON_TOPIC)


def redact(text: str) -> tuple[str, dict[str, str]]:
    found: dict[str, str] = {}
    for kind, pattern in PATTERNS:
        def swap(match: re.Match, kind=kind) -> str:
            key = f"[{kind}_{sum(k.startswith('[' + kind) for k in found) + 1}]"
            digits = re.sub(r"\D", "", match.group(0))
            found[key] = f"card ending {digits[-4:]}" if kind == "CARD" else match.group(0)
            return key
        text = re.sub(pattern, swap, text)
    return text, found


def restore(text: str, found: dict[str, str]) -> str:
    for key, value in found.items():
        text = text.replace(key, value)
    return text


def guarded(ticket: str, model, customer: str = "maya") -> tuple[str, Outcome | None]:
    if not relevant(ticket):
        return "(nothing: stopped before the model)", None
    safe, _ = redact(ticket)
    return safe, harness(safe, [], model, customer)
