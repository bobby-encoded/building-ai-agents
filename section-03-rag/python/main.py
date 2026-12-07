import os
import shutil
import sys
import tempfile
from pathlib import Path

from answer import (CITATION, NOT_FOUND, NotFinished, extractive_answer, fast_model, generate, local_model, rerank,
                    smart_model, unknown_citations, use_local_model, with_versions)
from evaluate import evaluate, load_golden
from rewrite import OFFLINE_LABEL, rewrite_search
from search import RERANK_DEPTH, SearchIndex, rerank_by_key_words

SECTION = Path(__file__).resolve().parents[1]
DEFAULT_ASK = "My order arrived cracked. Can I get a refund?"
TOP_K = 5
REWRITES = {"multi": "multi-query", "hyde": "HyDE"}


def load_dotenv(path: Path) -> None:
    if path.exists():
        for line in path.read_text().splitlines():
            key, _, value = line.strip().partition("=")
            if value and not key.startswith("#") and key not in os.environ:
                os.environ[key] = value


def main() -> None:
    load_dotenv(SECTION.parent / ".env")
    args = sys.argv[1:]
    live = "--live" in args
    if live and not os.environ.get("ANTHROPIC_API_KEY"):
        print("✗ --live needs ANTHROPIC_API_KEY (put it in .env at the repo root)")
        sys.exit(1)
    technique = ""
    if "--rewrite" in args:
        at = args.index("--rewrite")
        technique = args[at + 1] if at + 1 < len(args) else ""
        if technique not in REWRITES:
            print("--rewrite takes multi or hyde")
            sys.exit(2)
        del args[at:at + 2]
    local = "--local" in args and not live
    use_local_model(local)
    real = live or local
    words = [a for a in args if a not in ("--live", "--local", "--eval", "--compare", "--reindex", "--agent")]
    if "--reindex" in args:
        reindex(" ".join(words) or DEFAULT_ASK)
        return
    index = SearchIndex.build(SECTION / "docs", live, local)

    if "--agent" in args:
        agent(index, " ".join(words) or "My parcel never showed up", live, local, "--eval" in args)
        return
    if "--eval" in args:
        golden = SECTION / "golden.json"
        evaluate(index, load_golden(golden, "dev"), TOP_K, real, held_out=load_golden(golden, "held_out"))
        return

    ask = " ".join(words) or DEFAULT_ASK
    if "--compare" in args:
        compare(index, ask)
        return

    print(f"Question: {ask}")
    if live:
        mode = f"live: {smart_model()} answers, {fast_model()} reranks"
    elif local:
        mode = f"local: {local_model()} reranks and answers (Ollama, on this machine)"
    else:
        mode = "offline: extractive stand-in, not a real model"
    print(f"Mode:     {mode}")
    print(f"Index:    {len(index.chunks)} chunks from {len({c.file for c in index.chunks})} articles, "
          f"embedder {index.embedder}")
    for chunk in index.chunks:
        if chunk.flagged:
            print(f"Flagged:  {chunk.source} looks like a prompt injection. It stays data, never instructions.")

    depth = RERANK_DEPTH
    if technique:
        queries, hits = rewrite_search(index, technique, ask, depth, real)
        print(f"\nRewrite:  {REWRITES[technique]} ({f'{mode.split(':')[0]}: {fast_model()}' if real else OFFLINE_LABEL})")
        for n, query in enumerate(queries):
            label = "original" if n == 0 else ("answer" if technique == "hyde" else f"rewrite {n}")
            print(f"  {label:<9} {query}")
    else:
        hits = index.hybrid_search(ask, depth)
    across = f" across {len(queries)} queries" if technique else ""
    print(f"\nRetrieved (hybrid BM25 + vector, fused with RRF{across}):")
    for n, (i, score) in enumerate(hits, start=1):
        print(f"  {n}  {score:.4f}  {index.chunks[i].source}")
    before = [i for i, _ in hits]
    hits = rerank(ask, index, hits, TOP_K) if real else rerank_by_key_words(ask, index, hits)[:TOP_K]
    by = fast_model() if real else "key words (offline stand-in, not a model)"
    print(f"\nReranked by {by}, top {TOP_K} of {len(before)}:")
    for n, (i, _) in enumerate(hits, start=1):
        print(f"  {n}  was {before.index(i) + 1}  {index.chunks[i].source}")

    answer = generate(ask, index, hits) if real else extractive_answer(ask, index, hits)
    print(f"\nAnswer{'' if real else ' (offline stand-in: retrieved sentences, quoted as-is)'}:\n{answer}")
    cited, bad = CITATION.findall(answer), unknown_citations(answer, index, hits)
    if bad:
        print(f"\nCitations: {len(bad)} NOT in the retrieved set: {', '.join(bad)}")
    elif not cited and answer.strip() != NOT_FOUND:
        print("\nCitations: none, but the answer isn't \"I don't know\": treat it as uncited")
    else:
        print(f"\nCitations: {f'{len(cited)} checked, all point at retrieved chunks' if cited else 'none'}")


def reindex(ask: str) -> None:
    with tempfile.TemporaryDirectory() as folder:
        docs = Path(folder)
        for path in sorted((SECTION / "docs").glob("*.md")):
            shutil.copy(path, docs / path.name)
        index = SearchIndex.build(docs)
        print(f"Question: {ask}")
        print(f"Index:    {len(index.chunks)} chunks from {len({c.file for c in index.chunks})} articles "
              "(a copy of docs/ in a temp folder)")

        def first_line() -> str:
            hits = index.search(ask, TOP_K)
            return with_versions(extractive_answer(ask, index, hits), index, hits).splitlines()[0]

        print(f"\nBefore:   {first_line()}")
        refunds = docs / "refunds.md"
        refunds.write_text(refunds.read_text(encoding="utf-8").replace("within 30 days", "within 14 days"), encoding="utf-8")
        print('Edit:     refunds.md, "within 30 days" → "within 14 days"')
        dropped, added = index.update_file(refunds)
        print(f"Re-index: refunds.md only: dropped {dropped} chunks, added {added}")
        print(f"After:    {first_line()}")
        (docs / "international.md").unlink()
        dropped, added = index.update_file(docs / "international.md")
        print(f"\nWithdraw: international.md deleted: dropped {dropped} chunks, added {added}; "
              f"now {len(index.chunks)} chunks from {len({c.file for c in index.chunks})} articles")


def agent(index: SearchIndex, ask: str, live: bool, local: bool, evaluate_designs: bool) -> None:
    from agentic import DESIGNS, MAX_SEARCHES, SearchingStandIn, answer_question, compare_designs
    if live:
        from models import ClaudeModel
        model = ClaudeModel(smart_model())
        label = f"live: {model.model}"
    elif local:
        from local_model import LocalModel
        model = LocalModel(local_model())
        label = f"local: {model.model} (Ollama, on this machine)"
    else:
        model = SearchingStandIn()
        label = SearchingStandIn.label
    if evaluate_designs:
        golden = SECTION / "golden.json"
        compare_designs(model, label, index, load_golden(golden, "dev"), load_golden(golden, "held_out"))
        return
    print(f"Question: {ask}")
    print(f"Mode:     {label}")
    print(f"Design:   {DESIGNS['agent']} (search_help_articles, at most {MAX_SEARCHES} searches)\n")
    out = answer_question(model, ask, index, "agent", log=print)
    print(f"\nAnswer:\n{out.answer}")
    cited = CITATION.findall(out.answer)
    bad = [c for c in cited if c not in out.allowed]
    if bad:
        print(f"\nCitations: {len(bad)} NOT in any search result: {', '.join(bad)}")
    else:
        print(f"\nCitations: {f'{len(cited)} checked, all point at searched chunks' if cited else 'none'}")
    estimated = " (estimated: the stand-in has no real counts)" if not (live or local) else ""
    print(f"Cost:     {out.searches} search{'es' if out.searches != 1 else ''}, {out.calls} model calls, about {out.tokens_in:,} tokens in{estimated}")


def compare(index: SearchIndex, ask: str) -> None:
    print(f"Question: {ask}")
    print(f"Index:    {len(index.chunks)} chunks from {len({c.file for c in index.chunks})} articles, "
          f"embedder {index.embedder}")
    for title, hits in (("BM25 (exact words)", index.keyword_search(ask, TOP_K)),
                        (f"Vector ({index.embedder})", index.vector_search(ask, TOP_K)),
                        ("Hybrid (both, fused with RRF)", index.hybrid_search(ask, TOP_K))):
        print(f"\n{title}:")
        for n, (i, score) in enumerate(hits, start=1):
            print(f"  {n}  {score:.4f}  {index.chunks[i].source}")
        if not hits:
            print("  (nothing: no chunk shares a word with the question)")


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    try:
        main()
    except NotFinished as error:
        print(f"✗ {error}")
        sys.exit(1)
