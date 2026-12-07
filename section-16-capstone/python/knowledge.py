from __future__ import annotations

import importlib
import math
import os
import re
from dataclasses import dataclass
from pathlib import Path

from config import DATA
from guardrails import injection_hits

STOPWORDS = set("""a an and are as at be but by can do does did for from get got has have how i if in into is it its
me my of on or our please so than that the their them then there these they this to us was we what when where which
who why will with would you your yours still after before about any anything just also need want like should could""".split())
K1, B = 1.2, 0.75
SEARCHES = ("bm25", "vector", "hybrid", "rerank")
RERANK_DEPTH = 5


def build(name: str):
    folder = "reference" if os.environ.get("DESK_BUILD") == "reference" else "upgrades"
    return importlib.import_module(f"{folder}.{name}")


def search_mode(mode: str | None = None) -> str:
    mode = mode or os.environ.get("DESK_SEARCH") or "bm25"
    if mode not in SEARCHES:
        raise SystemExit(f"DESK_SEARCH must be one of {', '.join(SEARCHES)}, not {mode!r}")
    return mode


def stem(word: str) -> str:
    if len(word) > 4 and word.endswith("ies"):
        return word[:-3] + "y"
    if len(word) > 4 and word.endswith(("ches", "shes", "sses", "xes")):
        return word[:-2]
    if len(word) > 3 and word.endswith("s") and not word.endswith(("ss", "us")):
        return word[:-1]
    if len(word) > 5 and word.endswith("ing"):
        return word[:-3]
    return word


def tokens(text: str) -> list[str]:
    return [stem(w) for w in re.findall(r"[a-z0-9]+", text.lower())]


def key_words(text: str) -> list[str]:
    seen: list[str] = []
    for w in re.findall(r"[a-z0-9]+", text.lower()):
        if w not in STOPWORDS and stem(w) not in seen:
            seen.append(stem(w))
    return seen


@dataclass
class Section:
    key: str
    heading: str
    text: str
    removed: list[str]
    terms: list[str]


@dataclass
class Hit:
    section: Section
    score: float


@dataclass
class Found:
    """What a search returns: the hits, and the 3.8 grade on the top one."""
    hits: list[Hit]
    good: bool
    why: str


def load_sections(folder: Path = DATA / "articles") -> list[Section]:
    sections: list[Section] = []
    for path in sorted(folder.glob("*.md")):
        for block in re.split(r"^## ", path.read_text(encoding="utf-8"), flags=re.MULTILINE)[1:]:
            heading, _, body = block.partition("\n")
            heading = heading.strip()
            kept, removed = [], []
            for line in body.strip().splitlines():
                (removed if injection_hits(line) else kept).append(line)
            text = "\n".join(kept).strip()
            if heading == "See also":
                continue
            sections.append(Section(f"{path.name}#{heading}", heading, text, removed,
                                    tokens(heading) * 2 + tokens(text)))
    return sections


class Library:
    def __init__(self, mode: str | None = None, embedder=None) -> None:
        self.mode = search_mode(mode)
        self.embedder = embedder
        self.model = None
        self.reranks: list = []
        self.vectors: list[list[float]] | None = None
        self.query_vectors: dict[str, list[float]] = {}
        self.sections = load_sections()
        self.average = sum(len(s.terms) for s in self.sections) / len(self.sections)
        n = len(self.sections)
        frequency: dict[str, int] = {}
        for s in self.sections:
            for t in set(s.terms):
                frequency[t] = frequency.get(t, 0) + 1
        self.idf = {t: math.log(1 + (n - df + 0.5) / (df + 0.5)) for t, df in frequency.items()}
        self.skills = load_skills()

    def article(self, key: str) -> str:
        return next((s.text for s in self.sections if s.key == key), "")

    def label(self) -> str:
        if self.mode == "bm25":
            return "bm25"
        kind = os.environ.get("DESK_EMBED") or "hashed"
        embeddings = "hashed vectors, not a real model" if kind == "hashed" else (
            os.environ.get("LOCAL_EMBED_MODEL") or "embeddinggemma" if kind == "local" else kind)
        if self.mode != "rerank":
            return f"{self.mode} ({embeddings})"
        reranker = self.model.name if getattr(self.model, "real", False) else "key words"
        return f"rerank ({embeddings}; reranked by {reranker})"

    def bm25_ranking(self, question: str) -> list[int]:
        wanted = key_words(question)
        scores = []
        for s in self.sections:
            score = 0.0
            for t in wanted:
                tf = s.terms.count(t)
                if tf:
                    score += self.idf[t] * tf * (K1 + 1) / (tf + K1 * (1 - B + B * len(s.terms) / self.average))
            scores.append(score)
        return [i for i in sorted(range(len(scores)), key=lambda i: (-scores[i], i)) if scores[i] > 0]

    def embed_queries(self, questions: list[str]) -> None:
        if self.embedder is None:
            from embedders import make_embedder
            self.embedder = make_embedder()
        if self.vectors is None:
            self.vectors = self.embedder.embed([f"{s.heading}\n{s.text}" for s in self.sections])
        missing = [q for q in dict.fromkeys(questions) if q not in self.query_vectors]
        if missing:
            embed_query = getattr(self.embedder, "embed_query", self.embedder.embed)
            self.query_vectors.update(zip(missing, embed_query(missing)))

    def vector_ranking(self, question: str) -> list[int]:
        self.embed_queries([question])
        return build("search").vector_ranking(self.query_vectors[question], self.vectors)

    def ranking(self, question: str) -> list[int]:
        if self.mode == "bm25":
            return self.bm25_ranking(question)
        if self.mode == "vector":
            return self.vector_ranking(question)
        fused = build("search").fuse([self.bm25_ranking(question), self.vector_ranking(question)])
        if self.mode == "hybrid":
            return fused
        return self.rerank(question, fused[:RERANK_DEPTH]) + fused[RERANK_DEPTH:]

    def rerank(self, question: str, shortlist: list[int]) -> list[int]:
        search = build("search")
        if self.model is None or not getattr(self.model, "real", False):
            wanted = set(key_words(question))
            return search.rerank_by_key_words(wanted, [(i, set(self.sections[i].terms)) for i in shortlist])
        prompt = search.rerank_prompt(question, [(self.sections[i].heading, self.sections[i].text) for i in shortlist])
        step = self.model.next("You rank help articles for a shop's support desk.", [{"role": "user", "text": prompt}], [])
        self.reranks.append(step)
        reply = step.text or ""
        best = shortlist[search.pick(reply, len(shortlist))]
        return [best] + [i for i in shortlist if i != best]

    def search(self, question: str, k: int = 3) -> Found:
        wanted = key_words(question)
        order = self.ranking(question)[:k]
        hits = [Hit(self.sections[i], 1.0 / rank) for rank, i in enumerate(order, start=1)]
        if not hits:
            return Found([], False, f"0 of {len(wanted)} key words")
        found = [w for w in wanted if w in hits[0].section.terms]
        good = bool(wanted) and 2 * len(found) >= len(wanted)
        return Found(hits, good, f"{len(found)} of {len(wanted)} key words")

    def answer(self, question: str) -> tuple[str, str]:
        found = self.search(question)
        if not found.good:
            return "", ""
        section = found.hits[0].section
        sentence = answer_sentence(question, section.text)
        return (f"{sentence} [{section.key}]", section.key) if sentence else ("", "")


def answer_sentence(question: str, text: str) -> str:
    wanted = set(key_words(question))
    sentences = [x for x in re.split(r"(?<=[.!?])\s+", text.replace("\n", " ")) if x]
    scores = [len(wanted & set(tokens(x))) for x in sentences]
    if not scores or max(scores) == 0:
        return ""
    return sentences[scores.index(max(scores))]



@dataclass
class Skill:
    name: str
    description: str
    body: str


def load_skills(folder: Path = DATA / "skills") -> list[Skill]:
    skills = []
    for path in sorted(folder.glob("*/SKILL.md")):
        _, front, body = path.read_text(encoding="utf-8").split("---\n", 2)
        fields = dict(line.split(": ", 1) for line in front.strip().split("\n"))
        skills.append(Skill(fields["name"], fields["description"], body.strip()))
    return skills


def long_words(text: str) -> set[str]:
    return {stem(w) for w in re.findall(r"[a-z]{4,}", text.lower()) if w not in STOPWORDS}


def pick_skill(question: str, skills: list[Skill]) -> Skill | None:
    scores = [len(long_words(question) & long_words(s.description)) for s in skills]
    return skills[scores.index(max(scores))] if scores and max(scores) > 0 else None


def skill_answer(question: str, skill: Skill) -> str:
    rules = [line[2:] for line in skill.body.splitlines() if line.startswith("- ")]
    scores = [len(long_words(question) & long_words(r)) for r in rules]
    return f"{rules[scores.index(max(scores))]} [{skill.name}]"
