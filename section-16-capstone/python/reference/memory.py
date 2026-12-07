from __future__ import annotations

import re

KEEP_DAYS = 90
LASTING = re.compile(r"\b(?:i(?:'d| would)? prefer|i'd rather|please always|always send|please don't|please do not|"
                     r"never send|leave (?:it|the parcel|parcels)|my (?:building|door|buzzer|porch))\b", re.I)
FORGET = re.compile(r"\bforget (?:me|about me|what you know|everything|all of it)\b|\bstop remembering\b", re.I)
SENTENCE = re.compile(r"(?<=[.!?])\s+")


def facts_to_keep(text: str) -> list[str]:
    return [s.strip() for s in SENTENCE.split(text) if LASTING.search(s)]


def wants_forgetting(text: str) -> bool:
    return bool(FORGET.search(text))


def expires_at(now: int) -> int:
    return now + KEEP_DAYS * 24 * 60 * 60


def memory_note(remembered: list[tuple[str, str]]) -> str:
    lines = "\n".join(f"- {fact} [{run}]" for fact, run in remembered)
    return ("[Desk memory, not from this ticket] What this customer told us in earlier tickets. Use it only if it helps "
            f"with this ticket:\n{lines}")
