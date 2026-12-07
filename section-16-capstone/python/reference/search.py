from __future__ import annotations

import re

RRF_K = 60


def vector_ranking(question: list[float], sections: list[list[float]]) -> list[int]:
    scores = [sum(a * b for a, b in zip(question, row)) for row in sections]
    return sorted(range(len(sections)), key=lambda i: (-scores[i], i))


def fuse(rankings: list[list[int]]) -> list[int]:
    fused: dict[int, float] = {}
    for ranking in rankings:
        for position, doc in enumerate(ranking, start=1):
            fused[doc] = fused.get(doc, 0.0) + 1.0 / (RRF_K + position)
    return sorted(fused, key=lambda doc: (-fused[doc], doc))


def rerank_by_key_words(wanted: set[str], candidates: list[tuple[int, set[str]]]) -> list[int]:
    return [doc for doc, _ in sorted(candidates, key=lambda c: -len(wanted & c[1]))]


def rerank_prompt(question: str, passages: list[tuple[str, str]]) -> str:
    listed = "\n".join(f"<passage number=\"{n}\">\n{heading}: {text}\n</passage>"
                       for n, (heading, text) in enumerate(passages, start=1))
    return (f"A customer asked: {question}\n\n{listed}\n\n"
            "Which passage answers the question best? Reply with its number only.")


def pick(reply: str, count: int) -> int:
    found = re.search(r"\d+", reply)
    n = int(found.group()) - 1 if found else -1
    return n if 0 <= n < count else 0
