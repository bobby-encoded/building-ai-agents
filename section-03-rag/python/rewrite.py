from __future__ import annotations

import re

from answer import ask_model, fast_model
from search import CANDIDATES, Hit, SearchIndex, reciprocal_rank_fusion

MAX_REWRITES = 3

PHRASES = [
    ("a week", "7 days"),
    ("money back", "refund"),
    ("send it back", "return it"),
    ("send back", "return"),
    ("did not like", "change of mind"),
    ("changed my mind", "change of mind"),
    ("never showed up", "lost parcel"),
    ("never arrived", "lost parcel"),
    ("package", "parcel"),
    ("swap", "exchange"),
    ("chipped", "damaged"),
    ("close my account", "delete my account"),
    ("taxes", "import duties"),
    ("pay with", "payment methods"),
]

OFFLINE_LABEL = "offline stand-in: phrase table, not a real model"


def phrase_pattern(phrase: str) -> re.Pattern[str]:
    return re.compile(r"\b" + re.escape(phrase) + r"\b", re.IGNORECASE)


def swap_phrase(text: str, phrase: str, replacement: str) -> str:
    return phrase_pattern(phrase).sub(lambda _: replacement, text)


def in_shop_words(question: str) -> str:
    for phrase, replacement in PHRASES:
        question = swap_phrase(question, phrase, replacement)
    return question


def keep_original_first(question: str, rewrites: list[str]) -> list[str]:
    queries = [question]
    for rewrite in rewrites:
        rewrite = rewrite.strip()
        if rewrite and rewrite.lower() not in [q.lower() for q in queries]:
            queries.append(rewrite)
    return queries[:1 + MAX_REWRITES]



def offline_rewrites(question: str) -> list[str]:
    matched = [(p, r) for p, r in PHRASES if phrase_pattern(p).search(question)]
    rewrites = [swap_phrase(question, p, r) for p, r in matched[:2]]
    if len(matched) > 1:
        rewrites.append(in_shop_words(question))
    return keep_original_first(question, rewrites)


def live_rewrites(question: str) -> list[str]:
    reply = ask_model(fast_model(),
                       f"Rewrite the customer's question {MAX_REWRITES} different ways for searching an online "
                       "shop's help articles. Use the words a help article would use (refund, return, exchange, "
                       "parcel, delivery, payment). Reply with one rewrite per line and nothing else.",
                       question)
    lines = [re.sub(r"^\s*(?:[-*]|\d+[.)])\s*", "", line) for line in reply.splitlines()]
    return keep_original_first(question, lines)


def rewrites(question: str, live: bool) -> list[str]:
    return live_rewrites(question) if live else offline_rewrites(question)


def multi_query_search(index: SearchIndex, queries: list[str], k: int) -> list[Hit]:
    rankings: list[list[Hit]] = []
    for query in queries:
        rankings.append(index.vector_search(query, CANDIDATES))
        rankings.append(index.keyword_search(query, CANDIDATES))
    return reciprocal_rank_fusion(rankings, k)



def offline_hypothetical(question: str) -> str:
    return in_shop_words(question)


def live_hypothetical(question: str) -> str:
    return ask_model(fast_model(),
                      "Write a two-sentence answer to the customer's question as it might appear in an online "
                      "shop's help article. If you don't know the shop's policy, write a plausible one: the text "
                      "is only used for search, never shown to the customer.",
                      question).strip()


def hypothetical(question: str, live: bool) -> str:
    return live_hypothetical(question) if live else offline_hypothetical(question)


def hyde_search(index: SearchIndex, question: str, answer: str, k: int) -> list[Hit]:
    rankings = [index.vector_search(question, CANDIDATES), index.keyword_search(question, CANDIDATES)]
    if answer.strip().lower() != question.strip().lower():
        rankings.append(index.vector_search(answer, CANDIDATES))
    return reciprocal_rank_fusion(rankings, k)



def rewrite_search(index: SearchIndex, technique: str, question: str, k: int,
                   live: bool = False) -> tuple[list[str], list[Hit]]:
    if technique == "multi":
        queries = rewrites(question, live)
        return queries, multi_query_search(index, queries, k)
    answer = hypothetical(question, live)
    return keep_original_first(question, [answer]), hyde_search(index, question, answer, k)
