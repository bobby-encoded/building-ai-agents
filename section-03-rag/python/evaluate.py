from __future__ import annotations

import json
from pathlib import Path
from typing import Callable

from answer import fast_model, model_label, rerank
from rewrite import OFFLINE_LABEL, rewrite_search
from search import RERANK_DEPTH, SearchIndex

Golden = list[tuple[str, list[str]]]


def load_golden(path: Path, split: str | None = None) -> Golden:
    return [(row["question"], row["expected"]) for row in json.loads(path.read_text(encoding="utf-8"))
            if split is None or row.get("split", "dev") == split]


def answerable(golden: Golden) -> Golden:
    return [(question, expected) for question, expected in golden if expected]


def recall_at_k(ranked: list[str], expected: list[str], k: int) -> float:
    top = ranked[:k]
    found = 0
    for source in expected:
        if source in top:
            found += 1
    return found / len(expected)


def reciprocal_rank(ranked: list[str], expected: list[str], k: int) -> float:
    for position, source in enumerate(ranked[:k], start=1):
        if source in expected:
            return 1.0 / position
    return 0.0


def score(results: list[list[str]], golden: Golden, k: int) -> tuple[float, float, float]:
    r1 = rk = mrr = 0.0
    for ranked, (_, expected) in zip(results, golden):
        r1 += recall_at_k(ranked, expected, 1)
        rk += recall_at_k(ranked, expected, k)
        mrr += reciprocal_rank(ranked, expected, k)
    n = len(golden)
    return r1 / n, rk / n, mrr / n


def top_hit_right(results: list[list[str]], golden: Golden) -> list[bool]:
    return [bool(ranked) and ranked[0] in expected for ranked, (_, expected) in zip(results, golden)]


def verdict(name: str, base: tuple[float, float, float], new: tuple[float, float, float], k: int,
            fixed: int, broken: int) -> str:
    (_, base_rk, base_mrr), (_, rk, mrr) = base, new
    better = rk > base_rk + 1e-9 or mrr > base_mrr + 1e-9
    worse = rk < base_rk - 1e-9 or mrr < base_mrr - 1e-9
    change = f"recall@{k} {base_rk:.2f} → {rk:.2f}, MRR {base_mrr:.2f} → {mrr:.2f}"
    if better and not worse:
        call = f"KEEP  {change} (rank 1: fixes {fixed}, breaks {broken})"
    elif worse:
        call = f"DROP  {change}: worse than plain hybrid on at least one metric"
    else:
        call = "DROP  no change on recall@k or MRR: an extra model call for nothing"
    return f"  {name:<21} {call}"


def evaluate(index: SearchIndex, golden: Golden, k: int = 5, live: bool = False,
             log: Callable[[str], None] = print, held_out: Golden | None = None) -> None:
    no_answer = len(golden) - len(answerable(golden)) + len(held_out or []) - len(answerable(held_out or []))
    golden, held_out = answerable(golden), answerable(held_out) if held_out else held_out
    reranked = ((lambda q, n: rerank(q, index, index.hybrid_search(q, RERANK_DEPTH), n)) if live else index.search)
    methods = [
        ("vector", index.vector_search), ("bm25", index.keyword_search), ("hybrid", index.hybrid_search),
        ("hybrid + rerank", reranked),
        ("hybrid + multi-query", lambda q, n: rewrite_search(index, "multi", q, n, live)[1]),
        ("hybrid + HyDE", lambda q, n: rewrite_search(index, "hyde", q, n, live)[1]),
    ]
    rewriter = f"{model_label()}: {fast_model()}" if live else OFFLINE_LABEL
    held = f" + {len(held_out)} held out" if held_out else ""
    log(f"Golden set: {len(golden)} dev questions{held}   embedder: {index.embedder}   k={k}")
    if no_answer:
        log(f"            (and {no_answer} with no answer in the articles: no right chunk to rank, so retrieval as a tool scores it)")
    log(f"Reranker:   {f'{model_label()}: {fast_model()}' if live else 'key words (offline stand-in, not a model)'}")
    log(f"Rewriter:   {rewriter}\n")
    if held_out:
        log("Dev set: the questions you look at and tune on (the phrase table was written from these)")
    scores, right, results = run_methods(index, methods, golden, k, log)
    misses = [f'  "{q}"  wanted {expected[0]}, got {ranked[0] if ranked else "nothing"}'
              for ranked, (q, expected) in zip(results["hybrid"], golden) if not ranked or ranked[0] not in expected]
    log(f"\nHybrid misses at rank 1: {len(misses)}")
    for line in misses:
        log(line)

    held_scores, held_right = {}, {}
    if held_out:
        log(f"\nHeld-out set: {len(held_out)} questions nobody tuned on (one question moves recall by {1 / len(held_out):.2f})")
        held_scores, held_right, _ = run_methods(index, methods[2:], held_out, k, log)

    log("\nRewrites: keep one only if it beats plain hybrid"
        f"{' on the held-out set' if held_out else ''}. Each costs a model call per question.")
    for label, name in (("multi-query", "hybrid + multi-query"), ("HyDE", "hybrid + HyDE")):
        for where, sc, rt in (("dev", scores, right), ("held out", held_scores, held_right)):
            if not sc:
                continue
            fixed = sum(1 for was, now in zip(rt["hybrid"], rt[name]) if now and not was)
            broken = sum(1 for was, now in zip(rt["hybrid"], rt[name]) if was and not now)
            title = f"{label if where == 'dev' else '':<12} {where}" if held_out else label
            log(verdict(title, sc["hybrid"], sc[name], k, fixed, broken))


def run_methods(index: SearchIndex, methods, golden: Golden, k: int, log: Callable[[str], None]):
    log(f"{'method':<20} {'recall@1':>9} {f'recall@{k}':>9} {'MRR':>6}")
    scores: dict[str, tuple[float, float, float]] = {}
    right: dict[str, list[bool]] = {}
    results: dict[str, list[list[str]]] = {}
    for name, search in methods:
        results[name] = [[index.chunks[i].source for i, _ in search(q, k)] for q, _ in golden]
        scores[name] = score(results[name], golden, k)
        right[name] = top_hit_right(results[name], golden)
        r1, rk, mrr = scores[name]
        log(f"{name:<20} {r1:>9.2f} {rk:>9.2f} {mrr:>6.2f}")
    return scores, right, results
