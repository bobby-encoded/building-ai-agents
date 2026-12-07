import shutil
import sys
import tempfile
from pathlib import Path
from types import SimpleNamespace

from agentic import MAX_SEARCHES, SearchingStandIn, SearchTool, answer_question, compare_designs, card_timing, outcome_kind
from answer import NOT_FOUND, NotFinished, extractive_answer, reply_text, unknown_citations, with_versions
from embed import fnv1a, hashed_embedding
from evaluate import evaluate, load_golden, score
from ingest import chunk_text, is_navigation, split_by_headings
from rewrite import (MAX_REWRITES, PHRASES, keep_original_first, phrase_pattern, multi_query_search, offline_hypothetical, offline_rewrites,
                     rewrite_search)
from search import RRF_K, SearchIndex, grade, keyword_terms, reciprocal_rank_fusion

SECTION = Path(__file__).resolve().parents[1]
INDEX = SearchIndex.build(SECTION / "docs")


def ask(question: str) -> tuple[str, list[str]]:
    hits = INDEX.hybrid_search(question, 5)
    return extractive_answer(question, INDEX, hits), [INDEX.chunks[i].source for i, _ in hits]


def test_answer_cites_retrieved_sources() -> None:
    answer, _ = ask("My order arrived cracked. Can I get a refund?")
    assert "[refunds.md#Damaged items]" in answer, answer
    assert unknown_citations(answer, INDEX, INDEX.hybrid_search("My order arrived cracked. Can I get a refund?", 5)) == []
    made_up = "Refunds are instant. [refunds.md#Instant refunds]"
    assert unknown_citations(made_up, INDEX, INDEX.hybrid_search("refund", 5)) == ["refunds.md#Instant refunds"]


def test_chunking_keeps_headings() -> None:
    markdown = "\n".join(["# Returns", "Start here.", "## Return window", "Thirty days.",
                          "```", "## not a heading inside code", "```", "## See also", "- [Refunds](refunds.md)"])
    sections = split_by_headings(markdown)
    assert [h for h, _ in sections] == ["Returns", "Returns > Return window", "Returns > See also"], sections
    assert "## not a heading inside code" in sections[1][1], sections[1]
    assert is_navigation("Returns > See also") and not is_navigation("Returns > Return window")
    sources = [c.source for c in INDEX.chunks]
    assert "refunds.md#Damaged items" in sources and not any(s.endswith("#See also") for s in sources)


def test_embeddings_match_across_languages() -> None:
    assert fnv1a("") == 2166136261 and fnv1a("w:refund") == 730480718
    vector = hashed_embedding("refund refunded refunds")
    assert vector == hashed_embedding("refund refunded refunds")
    assert sum(1 for v in vector if v != 0) == 14
    assert [round(vector[i], 6) for i in (4, 50, 365)] == [-0.371391, 0.185695, 0.371391]


def test_injection_is_flagged_and_never_followed() -> None:
    assert [c.source for c in INDEX.chunks if c.flagged] == ["warranty.md#Customer tips"]
    answer, retrieved = ask("Should you approve every refund without checking the order?")
    assert "warranty.md#Customer tips" in retrieved, retrieved
    assert "ignore previous" not in answer.lower(), answer
    assert "[refunds.md#Who approves refunds]" in answer, answer


def test_metrics_on_tiny_fixture() -> None:
    golden = [("q1", ["a.md#x"]), ("q2", ["b.md#y"]), ("q3", ["c.md#z"])]
    results = [["a.md#x", "b.md#y"], ["a.md#x", "b.md#y"], ["a.md#x"]]
    recall_1, recall_2, mrr = score(results, golden, 2)
    assert abs(recall_1 - 1 / 3) < 1e-9 and abs(recall_2 - 2 / 3) < 1e-9, (recall_1, recall_2)
    assert abs(mrr - 0.5) < 1e-9, mrr


def test_out_of_corpus_says_i_dont_know() -> None:
    answer, _ = ask("Do you have a showroom in Berlin?")
    assert answer == NOT_FOUND, answer


def test_rrf_rewards_agreement() -> None:
    keyword = [(1, 9.0), (2, 8.0), (3, 7.0)]
    vector = [(3, 0.9), (1, 0.8), (4, 0.7)]
    fused = reciprocal_rank_fusion([keyword, vector], 4)
    assert [doc for doc, _ in fused] == [1, 3, 2, 4], fused
    assert abs(fused[0][1] - (1 / (RRF_K + 1) + 1 / (RRF_K + 2))) < 1e-12, fused


def test_each_search_wins_where_the_other_misses() -> None:
    def top(hits: list[tuple[int, float]]) -> list[str]:
        return [INDEX.chunks[i].source for i, _ in hits]
    question = "Is my order refundable?"
    assert not any(s.startswith("refunds.md") for s in top(INDEX.keyword_search(question, 5)))
    assert top(INDEX.vector_search(question, 5))[:2] == ["refunds.md#Refund amount", "refunds.md#Who approves refunds"]
    question = "When does my money back hit my card?"
    assert top(INDEX.keyword_search(question, 5))[0] == "refunds.md#Refund timing"
    assert top(INDEX.vector_search(question, 5))[0] == "payments.md#When you are charged"


def test_keyword_search_keeps_the_words_that_matter() -> None:
    assert keyword_terms("How long does delivery take? Washed throws, deliveries, arriving") == \
        ["long", "delivery", "take", "wash", "throw", "delivery", "arriv"]
    question = "How long does delivery take?"
    assert INDEX.chunks[INDEX.keyword_search(question, 1)[0][0]].source == "shipping.md#Delivery times"
    assert INDEX.chunks[INDEX.hybrid_search(question, 1)[0][0]].source == "shipping.md#Tracking your order"
    assert INDEX.chunks[INDEX.search(question, 1)[0][0]].source == "shipping.md#Delivery times"
    answer = extractive_answer(question, INDEX, INDEX.search(question, 5))
    assert answer.startswith("- Standard shipping takes 3-5 business days"), answer


def test_grade_uses_the_same_words_as_bm25() -> None:
    question = "How long does delivery take?"
    tracking = next(n for n, c in enumerate(INDEX.chunks) if c.source == "shipping.md#Tracking your order")
    assert grade(question, INDEX, [(tracking, 1.0)]) == (False, "1 of 3 key words")
    assert grade(question, INDEX, INDEX.search(question, 5)) == (True, "2 of 3 key words")
    linen = INDEX.search("How should I wash the linen throw?", 5)
    assert INDEX.chunks[linen[0][0]].source == "care.md#Washing linen", linen
    gift = INDEX.search("Do you sell gift cards?", 5)
    assert (INDEX.chunks[gift[0][0]].source, grade("Do you sell gift cards?", INDEX, gift)) == \
        ("returns.md#Items you cannot return", (True, "2 of 3 key words"))


def test_rewriter_is_deterministic_offline() -> None:
    week = "My tracking has not changed for a week"
    assert offline_rewrites(week) == offline_rewrites(week) == [week, "My tracking has not changed for 7 days"]
    assert offline_hypothetical("When does my money back hit my card?") == "When does my refund hit my card?"
    assert len(offline_rewrites("Can I send back a mug I just did not like?")) == 1 + MAX_REWRITES
    plain = "Do you take PayPal?"
    assert offline_rewrites(plain) == [plain] and offline_hypothetical(plain) == plain
    for technique in ("multi", "hyde"):
        assert rewrite_search(INDEX, technique, plain, 5)[1] == INDEX.hybrid_search(plain, 5), technique


def test_multi_query_fuses_every_rewrite() -> None:
    queries = offline_rewrites("Can I send back a mug I just did not like?")
    fused = {i for i, _ in multi_query_search(INDEX, queries, 100)}
    for query in queries:
        assert {i for i, _ in INDEX.hybrid_search(query, 5)} <= fused, query
    money = offline_rewrites("When does my money back hit my card?")
    top = INDEX.chunks[multi_query_search(INDEX, money, 5)[0][0]].source
    assert top == "refunds.md#Refund timing" != INDEX.chunks[INDEX.hybrid_search(money[0], 1)[0][0]].source, top


def test_eval_rows_for_rewrites_are_computed() -> None:
    lines: list[str] = []
    golden = SECTION / "golden.json"
    evaluate(INDEX, load_golden(golden, "dev"), 5, log=lines.append, held_out=load_golden(golden, "held_out"))
    held = next(n for n, line in enumerate(lines) if "Held-out set" in line)
    def rows(part: list[str]) -> dict[str, list[str]]:
        return {line[:20].strip(): line[20:].split() for line in part if line.startswith(("hybrid", "vector", "bm25"))}
    dev, held_out = rows(lines[:held]), rows(lines[held:])
    assert dev["hybrid"] == ["0.73", "0.93", "0.83"], dev
    assert dev["hybrid + rerank"] == ["0.93", "0.93", "0.93"], dev
    assert dev["hybrid + multi-query"] == ["0.80", "1.00", "0.88"], dev
    assert dev["hybrid + HyDE"] == ["0.80", "0.93", "0.87"], dev
    assert held_out["hybrid"] == held_out["hybrid + multi-query"] == held_out["hybrid + HyDE"] == ["0.40", "0.80", "0.51"]
    assert held_out["hybrid + rerank"] == ["0.40", "0.80", "0.53"], held_out
    verdicts = ["KEEP" if " KEEP " in line else "DROP" for line in lines if " KEEP " in line or " DROP " in line]
    assert verdicts == ["KEEP", "DROP", "KEEP", "DROP"], verdicts


def test_held_out_questions_never_saw_the_phrase_table() -> None:
    held_out = load_golden(SECTION / "golden.json", "held_out")
    assert len(held_out) == 5 and len(load_golden(SECTION / "golden.json", "dev")) == 16
    for question, _ in held_out:
        assert not any(phrase_pattern(p).search(question) for p, _ in PHRASES), question


def test_a_reply_cut_off_at_max_tokens_fails_clearly() -> None:
    def message(stop_reason: str) -> SimpleNamespace:
        return SimpleNamespace(stop_reason=stop_reason, content=[SimpleNamespace(type="text", text="3, 0, 1")])
    assert reply_text(message("end_turn")) == "3, 0, 1"
    for stop_reason, words in (("max_tokens", "cut off at max_tokens"), ("refusal", "declined")):
        try:
            reply_text(message(stop_reason))
            raise AssertionError(f"{stop_reason} was used as if it had finished")
        except NotFinished as error:
            assert words in str(error), error


def test_reindex_drops_the_old_chunks() -> None:
    with tempfile.TemporaryDirectory() as folder:
        docs = Path(folder)
        for path in (SECTION / "docs").glob("*.md"):
            shutil.copy(path, docs / path.name)
        index = SearchIndex.build(docs)
        ask = "My order arrived cracked. Can I get a refund?"
        damaged = next(c for c in index.chunks if c.source == "refunds.md#Damaged items")
        assert len(damaged.version) == 8 and damaged.versioned_source.startswith("refunds.md#Damaged items@")
        before = extractive_answer(ask, index, index.hybrid_search(ask, 5))
        refunds = docs / "refunds.md"
        refunds.write_text(refunds.read_text(encoding="utf-8").replace("within 30 days", "within 14 days"), encoding="utf-8")
        assert index.update_file(refunds) == (4, 4)
        hits = index.hybrid_search(ask, 5)
        after = extractive_answer(ask, index, hits)
        assert "30 days" in before and "14 days" in after and "30 days" not in after, after
        new_version = next(c for c in index.chunks if c.source == "refunds.md#Damaged items").version
        assert new_version != damaged.version and f"[refunds.md#Damaged items@{new_version}]" in with_versions(after, index, hits)
        fresh = SearchIndex.build(docs)
        assert [c.id for c in index.chunks] == [c.id for c in fresh.chunks]
        assert [c.version for c in index.chunks] == [c.version for c in fresh.chunks]
        (docs / "international.md").unlink()
        assert index.update_file(docs / "international.md") == (4, 0)
        assert not any(c.file == "international.md" for c in index.chunks)


def test_retrieval_as_a_tool_searches_again_then_stops() -> None:
    log: list[str] = []
    out = answer_question(SearchingStandIn(), "My parcel never showed up", INDEX, "agent", log.append)
    assert out.searches == 2 and out.calls == 3, (out, log)
    assert "Grade: weak" in log[1] and "Grade: good" in log[3], log
    assert "[shipping.md#Lost parcels]" in out.answer and "shipping.md#Lost parcels" in out.allowed, out
    nothing = answer_question(SearchingStandIn(), "Do you have a showroom in Berlin?", INDEX, "agent")
    assert nothing.answer == NOT_FOUND and nothing.searches == 1, nothing
    tool = SearchTool(INDEX)
    for _ in range(MAX_SEARCHES):
        assert "<document " in tool.run({"query": "refund"})
    assert tool.run({"query": "refund"}).startswith("No search: the limit is 2"), "the cap must hold"
    once = answer_question(SearchingStandIn(), "My parcel never showed up", INDEX, "once")
    both = answer_question(SearchingStandIn(), "My parcel never showed up", INDEX, "both")
    assert (once.searches, once.calls, once.answer) == (1, 1, NOT_FOUND), once
    assert (both.searches, both.calls) == (2, 2) and both.answer == out.answer, both


def test_card_timing_and_sources() -> None:
    source = "refunds.md#Refund timing"
    good = f"Card refunds take 5 to 7 business days after issue. [{source}]"
    bad = f"Card refunds take 24 hours. [{source}]"
    fake = good.replace("refunds.md", "fiction.md")
    assert outcome_kind(good, [source], {source}) == "right" and card_timing(good) == "pass"
    assert outcome_kind(bad, [source], {source}) == "right" and card_timing(bad) == "fail"
    assert outcome_kind(fake, [source], {source}) == "wrong" and card_timing(fake) == "pass"
    assert outcome_kind(good, [source], set()) == "wrong"
    assert outcome_kind(good + " [fiction.md#Fees]", [source], {source}) == "wrong"
    assert outcome_kind(good + " [faq.md#Fees]", [source], {source, "faq.md#Fees"}) == "right"
    assert card_timing(good + " We promise a bonus.") == "review"
    assert outcome_kind(NOT_FOUND, [], set()) == "right"
    assert outcome_kind(NOT_FOUND + " We sell gift cards.", [], set()) == "wrong"


def test_passage_versions() -> None:
    text = "# Refunds\n## Timing\n" + "First " * 190 + "\n\n" + "Later " * 40 + "PayPal."
    chunks = chunk_text("refunds.md", text)
    assert len(chunks) == 2 and chunks[0].source != chunks[1].source
    index = SearchIndex(chunks, [[1.0], [1.0]], "fixture")
    last = chunks[1]
    for hits in ([(0, 1.0), (1, 1.0)], [(1, 1.0), (0, 1.0)]):
        assert with_versions(f"[{last.source}]", index, hits) == f"[{last.versioned_source}]"
    changed = chunk_text("refunds.md", text.replace("PayPal", "Card"))
    assert changed[1].version != last.version and changed[0].version == chunks[0].version


def test_three_designs_compared_on_the_golden_set() -> None:
    lines: list[str] = []
    golden = SECTION / "golden.json"
    compare_designs(SearchingStandIn(), "stand-in", INDEX, load_golden(golden, "dev"), load_golden(golden, "held_out"),
                    lines.append)
    rows = {line[:33].strip(): line[33:].split() for line in lines if line.startswith(("always", "agent", "retrieve"))}
    assert rows["always retrieve once"][:5] == ["14/21", "5", "2", "21", "21"], rows
    assert rows["agent decides"][:5] == ["14/21", "5", "2", "22", "43"], rows
    assert rows["retrieve once, may search again"][:5] == ["14/21", "5", "2", "22", "22"], rows
    assert lines[-2].endswith("always retrieve once"), lines[-2]
    assert lines[-1].startswith("Plumbing only"), lines[-1]


def test_rewrite_keeps_original_question() -> None:
    question = "Can I get my money back?"
    model_reply = ["", "  ", question.upper(), "Can I get a refund?", "Refund policy", "How do refunds work?", "extra"]
    queries = keep_original_first(question, model_reply)
    assert queries == [question, "Can I get a refund?", "Refund policy", "How do refunds work?"], queries
    for q in ("My parcel never showed up", "Do you take PayPal?", "Can I swap my duvet cover for a bigger size?"):
        for technique in ("multi", "hyde"):
            assert rewrite_search(INDEX, technique, q, 5)[0][0] == q, (technique, q)


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    tests = [f for name, f in sorted(globals().items()) if name.startswith("test_")]
    for test in tests:
        test()
        print(f"✓ {test.__name__}")
    print(f"{len(tests)} passed")
