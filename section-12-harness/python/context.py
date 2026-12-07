from __future__ import annotations

import re
import tempfile
from pathlib import Path

from agent import CONTEXT_LIMIT, SYSTEM, Msg, tokens
from harness import CONTEXT_BUDGET, fit_context

TICKET = "Any news on the replacement? Please ship it where I asked."
FILLER = "thanks for the update on my order, " * 9
EARLY = [
    Msg("user", "The pour-over set from order 3141 arrived cracked. "
                "Please send the replacement to my studio at 12 Kiln Lane, not my home."),
    Msg("assistant", "Sorry about that. The replacement for order 3141 will go to 12 Kiln Lane once it's approved."),
    Msg("user", "Thanks. Please email me with updates. I can't take calls at work."),
    Msg("assistant", "Understood: updates by email only."),
]
CONVERSATION = EARLY + [Msg("assistant" if i % 2 else "user", FILLER) for i in range(56)]
FACTS = {"the address": "Kiln Lane", '"email only"': "email"}
KEEP_RECENT = 8


def summarise(messages: list[Msg]) -> str:
    kept: list[str] = []
    for m in messages:
        if m.role != "user":
            continue
        for sentence in re.split(r"(?<=[.!?])\s+", m.content.strip()):
            if re.search(r"\d|send|ship|email|call", sentence, re.IGNORECASE) and sentence not in kept:
                kept.append(sentence)
    return " ".join(kept)


def compact(messages: list[Msg], budget: int) -> tuple[list[Msg], int]:
    if tokens(messages) <= budget:
        return messages, 0
    start = max(i for i, m in enumerate(messages) if m.role == "user")
    middle = messages[1:start]
    older, recent = middle[:-KEEP_RECENT], middle[-KEEP_RECENT:]
    summary = Msg("system", f"[Summary of {len(older)} earlier messages] {summarise(older)}")
    return messages[:1] + [summary] + recent + messages[start:], len(older)


class Notes:

    def __init__(self, path: Path) -> None:
        self.path = path

    def write(self, fact: str) -> None:
        with self.path.open("a") as f:
            f.write(f"- {fact}\n")

    def read(self) -> str:
        return self.path.read_text() if self.path.exists() else ""


def with_notes(messages: list[Msg], notes: Notes, budget: int) -> list[Msg]:
    pinned = Msg("system", f"[Notes on this customer]\n{notes.read().strip()}")
    trimmed, _ = fit_context(messages, budget - len(pinned.content) // 4)
    return trimmed[:1] + [pinned] + trimmed[1:]


def strategies(notes: Notes) -> list[tuple[str, list[Msg]]]:
    everything = [Msg("system", SYSTEM), *CONVERSATION, Msg("user", TICKET)]
    return [("send everything", everything),
            ("trim", fit_context(everything, CONTEXT_BUDGET)[0]),
            ("compact", compact(everything, CONTEXT_BUDGET)[0]),
            ("notes + trim", with_notes(everything, notes, CONTEXT_BUDGET))]


def has(messages: list[Msg], text: str) -> bool:
    return any(text in m.content for m in messages)


def context_demo() -> None:
    print("Context engineering: four ways to fill the same window (offline; the summariser is rules, "
          "not a model)\n")
    print(f"  A returning customer: {len(CONVERSATION)} earlier messages, then \"{TICKET}\"")
    print("  The facts the reply needs are in the first four messages: ship to 12 Kiln Lane, updates by email.\n")
    with tempfile.TemporaryDirectory() as folder:
        notes = Notes(Path(folder) / "maya.md")
        notes.write("Replacement for order 3141 ships to her studio, 12 Kiln Lane, not home.")
        notes.write("Updates by email only; no calls at work.")
        rows = strategies(notes)
        print(f"  {'strategy':<17} {'tokens':<7} {f'fits {CONTEXT_LIMIT:,}':<11} " + "  ".join(
            f"{'has ' + name:<18}" for name in FACTS).rstrip())
        for name, messages in rows:
            cells = "  ".join(f"{'yes' if has(messages, text) else 'no':<18}" for text in FACTS.values())
            fits = "yes" if tokens(messages) <= CONTEXT_LIMIT else "no"
            print(f"  {name:<17} {f'{tokens(messages):,}':<7} {fits:<11} {cells}".rstrip())
        noted = rows[3][1]
        print(f"\n  Where the notes strategy's {tokens(noted):,} tokens go (budget {CONTEXT_BUDGET:,}): system prompt "
              f"{tokens(noted[:1])}, notes {tokens(noted[1:2])}, recent turns {tokens(noted[2:-1]):,}, "
              f"ticket {tokens(noted[-1:])}")
        _, folded = compact(rows[0][1], CONTEXT_BUDGET)
        print(f"\n== compact: one summary replaces {folded} older messages")
        print(f"  {rows[2][1][1].content}")
        print("\n== notes: notes/maya.md, written by the agent when it learned each fact, read back every turn")
        for line in notes.read().splitlines():
            print(f"  {line}")
    print("\n  Trim is cheap and forgets. Compaction keeps what the summary kept. Notes keep what the agent wrote down.")
