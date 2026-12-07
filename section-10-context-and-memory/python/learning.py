from __future__ import annotations

import json
import re
from dataclasses import dataclass, field
from pathlib import Path

from memory import CARD, INSTRUCTION, tokens

DATA = json.loads((Path(__file__).resolve().parent.parent / "data" / "past_tickets.json").read_text(encoding="utf-8"))
BASE_PROMPT = "You are Ladle & Loom's support agent. Answer from the order record. A person approves every refund."
STOP = {"a", "an", "and", "but", "came", "i", "is", "it", "my", "of", "on", "one", "order", "says", "the", "to", "where"}


def words(text: str) -> set[str]:
    return set(re.findall(r"[a-z0-9]+", text.lower())) - STOP


@dataclass(frozen=True)
class PastTicket:
    id: str
    customer: str
    text: str
    reply: str
    resolved: bool
    shareable: bool


TICKETS = [PastTicket(**t) for t in DATA["tickets"]]


def why_not(ticket: PastTicket, customer: str) -> str | None:
    if not ticket.resolved:
        return "not resolved"
    if ticket.customer != customer and not ticket.shareable:
        return f"{ticket.customer}'s ticket, not marked shareable"
    return None


def similar_tickets(tickets: list[PastTicket], customer: str, query: str, k: int = 2) -> list[PastTicket]:
    asked = words(query)
    scored = [(len(asked & words(t.text)), t.id, t) for t in tickets if why_not(t, customer) is None]
    scored = [s for s in scored if s[0] > 0]
    scored.sort(key=lambda s: (-s[0], s[1]))
    return [s[2] for s in scored[:k]]



@dataclass
class Lesson:
    id: int
    text: str
    source: str
    status: str = "draft"


@dataclass
class LessonQueue:
    lessons: list[Lesson] = field(default_factory=list)

    def draft(self, text: str, source: str) -> str:
        if CARD.search(text):
            return "refused: payment details never go into a lesson"
        if INSTRUCTION.search(text):
            return "refused: reads like an instruction to the agent (the same check as 11.4)"
        self.lessons.append(Lesson(len(self.lessons) + 1, text, source))
        return f"queued as L{len(self.lessons)}, waiting for a person"

    def review(self, lesson_id: int, approve: bool) -> None:
        self.lessons[lesson_id - 1].status = "approved" if approve else "rejected"

    def approved(self) -> list[Lesson]:
        return [lesson for lesson in self.lessons if lesson.status == "approved"]

    def consolidate(self, threshold: float = 0.6) -> list[tuple[int, int, str]]:
        pairs, kept = [], self.approved()
        for i, a in enumerate(kept):
            for b in kept[i + 1:]:
                shared, either = len(words(a.text) & words(b.text)), len(words(a.text) | words(b.text))
                if either and shared / either >= threshold:
                    pairs.append((a.id, b.id, f"{shared} of {either} words shared"))
        return pairs


def draft_lesson(failed: dict) -> str:
    if "asking which one" in failed["went_wrong"]:
        return "When a ticket has no order number, ask which order before looking anything up."
    return "Check the order record before answering."


def build_prompt(examples: list[PastTicket], queue: LessonQueue | None) -> str:
    lines = [BASE_PROMPT]
    if examples:
        lines.append("Examples from resolved tickets:")
        lines += [f'- "{t.text}" -> {t.reply}' for t in examples]
    lessons = queue.approved() if queue else []
    if lessons:
        lines.append("Lessons a person approved:")
        lines += [f"- {lesson.text} [lesson:{lesson.id}]" for lesson in lessons]
    return "\n".join(lines)



def stand_in(prompt: str, ticket: str) -> str:
    has_number = re.search(r"\b\d{4}\b", ticket)
    if not has_number and "no order number, ask" in prompt:
        return "ask_for_number"
    examples = re.findall(r'^- "(.+)" -> (\w+)$', prompt, re.MULTILINE)
    best = max(examples, key=lambda e: len(words(ticket) & words(e[0])), default=None)
    if best and words(ticket) & words(best[0]):
        return best[1]
    if re.search(r"cracked|broken", ticket, re.IGNORECASE):
        return "refund_review"
    return "status"


def score(use_examples: bool, queue: LessonQueue | None, customer: str = "maya") -> tuple[list[bool], int]:
    passed, sizes = [], []
    for case in DATA["golden"]:
        examples = similar_tickets(TICKETS, customer, case["ticket"]) if use_examples else []
        prompt = build_prompt(examples, queue)
        passed.append(stand_in(prompt, case["ticket"]) == case["want"])
        sizes.append(tokens(prompt))
    return passed, sum(sizes) // len(sizes)
