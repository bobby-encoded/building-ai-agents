from __future__ import annotations

import re
from dataclasses import dataclass
from pathlib import Path

import building_on  # noqa: F401
from agent import ScriptedModel
from harness import harness

CONTEXT_BUDGET = 100
TEMPLATES = [("maya", "Where is order 2718?"), ("maya", "Order 3141 arrived cracked, can I get a refund?"),
             ("leo", "Where is order 1618?"), ("maya", "Is order 2718 late? Where is it?"),
             ("leo", "Order 1618 arrived broken, refund please."),
             ("maya", "Following up: order 3141 arrived cracked, refund please.")]
BACKLOG = [TEMPLATES[i % len(TEMPLATES)] for i in range(24)]


class Crash(Exception):
    ...


@dataclass
class Day:
    done: int = 0
    compactions: int = 0
    skipped_refunds: int = 0


class Job:

    def __init__(self, folder: Path) -> None:
        self.todo_file, self.notes_file = folder / "todo.md", folder / "notes.md"

    def start(self, backlog: list[tuple[str, str]]) -> None:
        lines = [f"- [ ] T{n:02d} | {customer} | {text}" for n, (customer, text) in enumerate(backlog, start=1)]
        self.todo_file.write_text("\n".join(lines) + "\n", encoding="utf-8")
        self.notes_file.write_text("# notes\n", encoding="utf-8")

    def todo(self) -> list[tuple[bool, str, str, str]]:
        rows = []
        for line in self.todo_file.read_text(encoding="utf-8").splitlines():
            ticket_id, customer, text = line[6:].split(" | ", 2)
            rows.append((line.startswith("- [x]"), ticket_id, customer, text))
        return rows

    def tick(self, ticket_id: str) -> None:
        text = self.todo_file.read_text(encoding="utf-8")
        self.todo_file.write_text(text.replace(f"- [ ] {ticket_id} |", f"- [x] {ticket_id} |"), encoding="utf-8")

    def notes(self) -> list[str]:
        return self.notes_file.read_text(encoding="utf-8").splitlines()[1:]

    def note(self, line: str) -> None:
        with self.notes_file.open("a", encoding="utf-8") as f:
            f.write(line + "\n")


def short(text: str, n: int = 44) -> str:
    return text if len(text) <= n else text[:n - 1] + "…"


def tokens_of(lines: list[str]) -> int:
    return sum(len(line) // 4 for line in lines)


def _harness(customer: str, text: str) -> tuple[str, list[int]]:
    out = harness(text, [], ScriptedModel(), customer)
    return out.answer, out.pending


def work_day(job: Job, limit: int, log, handle=None, crash_at: int | None = None) -> Day:
    day = Day()
    notes = job.notes()
    context = [f"Job: answer the backlog in todo.md. {len(notes)} lines in notes.md."]
    since = ""
    for done, ticket_id, customer, text in job.todo():
        if done:
            continue
        if day.done == limit:
            break
        order = re.search(r"\b(\d{4})\b", text)
        earlier = next((n for n in job.notes() if order and n.startswith(f"refund requested: {order.group(1)} ")), "")
        if earlier and re.search(r"refund", text, re.IGNORECASE):
            answer = f"already requested ({earlier.split(' on ')[1]}); not asked again"
            day.skipped_refunds += 1
        else:
            answer, queued = handle(customer, text) if handle else _harness(customer, text)
            for n in queued:
                job.note(f"refund requested: {n} on {ticket_id}")
        job.tick(ticket_id)
        day.done += 1
        log(f"{ticket_id} {customer:<5} {text:<56} → {short(answer)}")
        context.append(f"{ticket_id} {customer}: {answer[:60]}")
        since = since or ticket_id
        if tokens_of(context) > CONTEXT_BUDGET:
            job.note(f"compacted: {since}-{ticket_id} done")
            log(f"  compact: context at {tokens_of(context)} tokens; {since}-{ticket_id} summarised to notes.md")
            context = [context[0], f"Summary: {since}-{ticket_id} done."]
            since = ""
            day.compactions += 1
        if crash_at is not None and int(ticket_id[1:]) == crash_at:
            raise Crash(f"crashed after {ticket_id} (--crash-at {crash_at})")
    return day
