from __future__ import annotations

import re
from dataclasses import dataclass
from pathlib import Path

from memory import tokens

SYSTEM = "You are the support agent for Ladle & Loom, a small online shop for kitchenware and home textiles."

SKILLS_DIR = Path(__file__).resolve().parents[1] / "skills"


@dataclass
class Skill:
    name: str
    description: str
    body: str


def load_all(folder: Path = SKILLS_DIR) -> list[Skill]:
    skills = []
    for path in sorted(folder.glob("*/SKILL.md")):
        _, front, body = path.read_text(encoding="utf-8").split("---\n", 2)
        fields = dict(line.split(": ", 1) for line in front.strip().split("\n"))
        skills.append(Skill(fields["name"], fields["description"], body.strip()))
    return skills


def index(skills: list[Skill]) -> str:
    return "Skills you can load with load_skill(name):\n" + "\n".join(f"- {s.name}: {s.description}" for s in skills)


def words(text: str) -> set[str]:
    return set(re.findall(r"[a-z]{4,}", text.lower()))


def best(text: str, options: list[str]) -> int:
    scores = [len(words(text) & words(option)) for option in options]
    top = max(scores, default=0)
    return scores.index(top) if top > 0 else -1


def pick(ticket: str, skills: list[Skill]) -> Skill | None:
    i = best(ticket, [s.description for s in skills])
    return skills[i] if i >= 0 else None


def answer(ticket: str, skill: Skill | None) -> str:
    if skill is None:
        return "A person will follow up."
    rules = [line[2:] for line in skill.body.split("\n") if line.startswith("- ")]
    return f"{rules[max(best(ticket, rules), 0)]} [{skill.name}]"


def cost(ticket: str, skills: list[Skill]) -> tuple[Skill | None, int, int]:
    all_in_prompt = tokens(SYSTEM + "\n\n" + "\n\n".join(s.body for s in skills) + "\n\n" + ticket)
    first = SYSTEM + "\n\n" + index(skills) + "\n\n" + ticket
    skill = pick(ticket, skills)
    on_demand = tokens(first)
    if skill:
        on_demand += tokens(first + f"\n\nload_skill({skill.name})\n\n" + skill.body)
    return skill, all_in_prompt, on_demand
