from __future__ import annotations

import math
import re
from pathlib import Path

from embed import embed, embedder_name
from ingest import Chunk, chunk_corpus, chunk_file, text_for_embedding

RRF_K = 60
CANDIDATES = 20
TITLE_BOOST = 2.0

KEYWORD_STOPWORDS = {
    "a", "an", "and", "any", "are", "as", "at", "be", "been", "but", "by", "can", "could", "did", "do", "does",
    "for", "from", "get", "had", "has", "have", "how", "i", "if", "in", "into", "is", "it", "its", "just", "me",
    "my", "now", "of", "on", "one", "only", "or", "our", "out", "over", "should", "so", "than", "that", "the",
    "their", "them", "then", "there", "these", "they", "this", "to", "too", "until", "up", "us", "very", "was",
    "we", "were", "what", "when", "where", "which", "who", "why", "will", "with", "would", "you", "your",
}
RERANK_DEPTH = 8

Hit = tuple[int, float]


def stem(word: str) -> str:
    if len(word) > 5 and word.endswith("ies"):
        word = word[:-3] + "y"
    elif len(word) > 5 and word.endswith("ing"):
        word = word[:-3]
    elif len(word) > 4 and word.endswith("ed"):
        word = word[:-2]
    elif len(word) > 3 and word.endswith("s") and not word.endswith("ss"):
        word = word[:-1]
    return word[:-1] if len(word) > 4 and word.endswith("e") else word


def keyword_terms(text: str) -> list[str]:
    return [stem(t) for t in re.findall(r"[a-z0-9]+", text.lower()) if len(t) > 1 and t not in KEYWORD_STOPWORDS]


class Bm25:

    def __init__(self, docs: list[list[str]], k1: float = 1.5, b: float = 0.75) -> None:
        self.k1, self.b = k1, b
        self.counts: list[dict[str, int]] = []
        for doc in docs:
            counts: dict[str, int] = {}
            for term in doc:
                counts[term] = counts.get(term, 0) + 1
            self.counts.append(counts)
        self.lengths = [len(d) for d in docs]
        self.avg_len = sum(self.lengths) / max(len(docs), 1)
        doc_freq: dict[str, int] = {}
        for counts in self.counts:
            for term in counts:
                doc_freq[term] = doc_freq.get(term, 0) + 1
        n = len(docs)
        self.idf = {t: math.log(1.0 + (n - df + 0.5) / (df + 0.5)) for t, df in doc_freq.items()}

    def scores(self, query_terms: list[str]) -> list[float]:
        result = []
        for counts, length in zip(self.counts, self.lengths):
            score = 0.0
            for term in query_terms:
                tf = counts.get(term, 0)
                if tf:
                    score += self.idf[term] * tf * (self.k1 + 1) / (tf + self.k1 * (1 - self.b + self.b * length / self.avg_len))
            result.append(score)
        return result


class SearchIndex:
    def __init__(self, chunks: list[Chunk], vectors: list[list[float]], embedder: str) -> None:
        self.chunks = chunks
        self.vectors = vectors
        self.embedder = embedder
        self.index_keywords()

    def index_keywords(self) -> None:
        self.bm25 = Bm25([keyword_terms(text_for_embedding(c)) for c in self.chunks])
        self.titles = Bm25([keyword_terms(c.heading.split(" > ")[-1]) for c in self.chunks])

    @staticmethod
    def build(docs_dir: Path, live: bool = False, local: bool = False) -> "SearchIndex":
        chunks = chunk_corpus(docs_dir)
        embedder = embedder_name(live, local)
        return SearchIndex(chunks, embed([text_for_embedding(c) for c in chunks], "document", embedder), embedder)

    def update_file(self, path: Path) -> tuple[int, int]:
        kept = [(c, v) for c, v in zip(self.chunks, self.vectors) if c.file != path.name]
        dropped = len(self.chunks) - len(kept)
        new = chunk_file(path) if path.exists() else []
        vectors = embed([text_for_embedding(c) for c in new], "document", self.embedder) if new else []
        rows = sorted(kept + list(zip(new, vectors)), key=lambda row: row[0].file)
        self.chunks, self.vectors = [c for c, _ in rows], [v for _, v in rows]
        self.index_keywords()
        return dropped, len(new)

    def vector_search(self, query: str, k: int) -> list[Hit]:
        q = embed([query], "query", self.embedder)[0]
        return rank([dot(row, q) for row in self.vectors], k)

    def keyword_search(self, query: str, k: int) -> list[Hit]:
        terms = keyword_terms(query)
        return rank([body + TITLE_BOOST * title
                     for body, title in zip(self.bm25.scores(terms), self.titles.scores(terms))], k)

    def hybrid_search(self, query: str, k: int) -> list[Hit]:
        return reciprocal_rank_fusion([self.vector_search(query, CANDIDATES),
                                       self.keyword_search(query, CANDIDATES)], k)

    def search(self, query: str, k: int) -> list[Hit]:
        return rerank_by_key_words(query, self, self.hybrid_search(query, RERANK_DEPTH))[:k]


def dot(a: list[float], b: list[float]) -> float:
    total = 0.0
    for x, y in zip(a, b):
        total += x * y
    return total


def rank(scores: list[float], k: int) -> list[Hit]:
    order = sorted(range(len(scores)), key=lambda i: (-scores[i], i))
    return [(i, scores[i]) for i in order[:k] if scores[i] > 0]


def reciprocal_rank_fusion(rankings: list[list[Hit]], k: int) -> list[Hit]:
    fused: dict[int, float] = {}
    for ranking in rankings:
        for position, (doc, _) in enumerate(ranking, start=1):
            fused[doc] = fused.get(doc, 0.0) + 1.0 / (RRF_K + position)
    order = sorted(fused, key=lambda d: (-fused[d], d))
    return [(d, fused[d]) for d in order[:k]]



def key_words(text: str) -> set[str]:
    return set(keyword_terms(text))


def key_words_found(query: str, index: SearchIndex, doc: int) -> tuple[set[str], set[str]]:
    wanted = key_words(query)
    return wanted, wanted & key_words(text_for_embedding(index.chunks[doc]))


def rerank_by_key_words(query: str, index: SearchIndex, hits: list[Hit]) -> list[Hit]:
    held = {doc: len(key_words_found(query, index, doc)[1]) for doc, _ in hits}
    return sorted(hits, key=lambda hit: -held[hit[0]])


def grade(query: str, index: SearchIndex, hits: list[Hit]) -> tuple[bool, str]:
    wanted, found = key_words_found(query, index, hits[0][0]) if hits else (key_words(query), set())
    return bool(wanted) and 2 * len(found) >= len(wanted), f"{len(found)} of {len(wanted)} key words"
