import csv
import math
import sys
from pathlib import Path
from time import perf_counter_ns

LAB = Path(__file__).resolve().parents[1]
ROOT = LAB.parents[1]
sys.path[:0] = [str(ROOT / folder / "python") for folder in ("section-03-rag", "section-16-capstone")]

from embed import hashed_embedding, embedder_name
from ingest import Chunk, text_for_embedding
from knowledge import Library, answer_sentence, key_words
from search import SearchIndex, rerank_by_key_words


def has_facts(text, facts):
    return all(fact in text for fact in facts.split("; "))


def compare():
    desk = Library()
    sections = desk.sections
    chunks = [Chunk(s.key, *s.key.split("#", 1), s.text) for s in sections]
    vectors = [hashed_embedding(text_for_embedding(c)) for c in chunks]
    index = SearchIndex(chunks, vectors, embedder_name(False, False))
    with (LAB / ("reserve.tsv" if "--reserve" in sys.argv else "cases.tsv")).open(encoding="utf-8") as file:
        cases = list(csv.DictReader(file, delimiter="\t"))
    for case in cases:
        if case["source"] != "-" and not has_facts(desk.article(case["source"]), case["fact"]):
            raise ValueError(case["ticket"])

    def retrieve(mode, q):
        if mode == "desk":
            hits = desk.search(q, 1).hits
            return hits[0].section if hits else None
        ranked = index.hybrid_search(q, 8)
        if mode == "rerank":
            ranked = rerank_by_key_words(q, index, ranked)
        return sections[ranked[0][0]] if ranked else None

    for mode in ("desk", "hybrid", "rerank"):
        totals = dict.fromkeys(("pass", "miss", "escalate", "decline"), 0)
        times = []
        for i in range(30 if "--time" in sys.argv else 1):
            for case in cases:
                start = perf_counter_ns()
                q = case["question"]
                section = retrieve(mode, q)
                wanted = set(key_words(q))
                good = section and wanted and 2 * len(wanted.intersection(section.terms)) >= len(wanted)
                sentence = answer_sentence(q, section.text) if good else ""
                times.append((perf_counter_ns() - start) / 1000)
                if i:
                    continue
                source = section.key if section else "-"
                if not sentence:
                    result = "decline" if case["source"] == "-" else "escalate"
                else:
                    result = "pass" if source == case["source"] and has_facts(sentence, case["fact"]) else "miss"
                totals[result] += 1
                print(f"{mode} {case['ticket']} {result} | {source} | {sentence or '-'}")
        print(mode, *(f"{k}={v}" for k, v in totals.items()))
        if "--time" in sys.argv:
            print(f"{mode} p95={sorted(times)[math.ceil(.95 * len(times)) - 1]:.0f} us, model calls=0")


if __name__ == "__main__":
    if "--stream" in sys.argv:
        from stream import serve
        serve()
    else:
        compare()
