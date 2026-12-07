# Upgrade 1: search that finds the right article

One of the [five upgrades](upgrades.md) to [the capstone](../README.md).

The desk searches its help articles with BM25, the keyword search from section 3. On the 30 customer questions in
`data/retrieval.jsonl` it puts the right article first 21 times. The misses are questions in a customer's own words:
"The mug came smashed in the box" shares no useful word with the article on damaged items.

In this upgrade you add the rest of section 3's search to the desk: vector search, fusion, and two rerankers. Then the
release gate measures each one, and you decide which the desk keeps.

## What you build

Everything goes in one file: `python/upgrades/search.py`, or `csharp/Upgrades/Search.cs`. It starts with five empty
functions. The desk already knows when to call them. Your job is what they return.

| Function | What it does |
|---|---|
| `vector_ranking(question, sections)` | Every section, ordered by how close its vector is to the question's (the dot product). Ties keep their order |
| `fuse(rankings)` | Reciprocal rank fusion: each section scores 1 / (60 + its rank) in every list it appears in, and the totals decide the order |
| `rerank_by_key_words(wanted, candidates)` | The offline reranker: the shortlist ordered by how many of the question's key words each section holds |
| `rerank_prompt(question, passages)` | The prompt for a model reranker: the question, each passage numbered in its own tags, and "reply with its number only" |
| `pick(reply, count)` | Reads the model's reply. Anything that isn't a passage number keeps the first one |

The searches are switched with `DESK_SEARCH`: `bm25` (the default), `vector`, `hybrid` (BM25 and vectors, fused) and
`rerank` (hybrid, then the top 5 reranked). The reranker is the key-word one on the scripted model, and the desk's own
model with `DESK_MODEL=local` or `claude`.

## Build it, one test at a time

```bash
cd section-16-capstone/python
uv run upgrade_tests.py search          # C#: dotnet run -- --upgrade-tests search
```

At first every test says "not built yet". Build the functions in the order of the table above and run the tests after
each one. When all eight pass, your search is in the desk.

Stuck? `DESK_BUILD=reference` runs the finished version of every upgrade, in `python/reference/` and
`csharp/Reference/`. Run the tests with it to see what passing looks like, or read it once you've had a go.

## Measure it

The gate has a retrieval check, and it runs on its own:

```bash
uv run evals.py --only retrieval                                   # BM25
DESK_SEARCH=vector uv run evals.py --only retrieval
DESK_SEARCH=hybrid uv run evals.py --only retrieval
DESK_SEARCH=rerank uv run evals.py --only retrieval
```

Offline the vectors are hashed word pieces, not a real model, so expect little change. Then run the same four with
real embeddings, and Gemma 4 as the reranker:

```bash
DESK_EMBED=local DESK_MODEL=local DESK_SEARCH=vector uv run evals.py --only retrieval
```

These are the results on 22 December 2026: free models on your own machine (embeddinggemma and Gemma 4 through Ollama)
and paid ones (Voyage's `voyage-4` and OpenAI's `text-embedding-3-small` embeddings, Claude Haiku 5.5 as the
reranker):

| Search | Right article first | In the top 3 | MRR | Each question costs |
|---|---|---|---|---|
| BM25 | 21 of 30 | 23 of 30 | 0.74 | nothing |
| Vector, embeddinggemma | 29 of 30 | 30 of 30 | 0.98 | one embedding, free |
| Vector, Voyage | 29 of 30 | 30 of 30 | 0.98 | one paid embedding |
| Vector, OpenAI `text-embedding-3-small` | 26 of 30 | 30 of 30 | 0.92 | one paid embedding |
| Hybrid, embeddinggemma | 25 of 30 | 26 of 30 | 0.87 | one embedding, free |
| Hybrid, Voyage | 25 of 30 | 26 of 30 | 0.88 | one paid embedding |
| Hybrid, OpenAI | 25 of 30 | 26 of 30 | 0.87 | one paid embedding |
| Hybrid, reranked by Gemma 4 | 28 of 30 | 28 of 30 | 0.94 | a local model call, about 10 s |
| Hybrid (Voyage), reranked by Claude Haiku | 28 of 30 | 28 of 30 | 0.94 | a Haiku call: about 0.5 s and $0.05 per 1,000 questions |

MRR (mean reciprocal rank) is 1 when the right article is always first, 0.5 when it's always second.

The same runs on paid models need keys in `section-16-capstone/.env` (the capstone reads only its own):
`VOYAGE_API_KEY` or `OPENAI_API_KEY` for the embeddings, and `ANTHROPIC_API_KEY` for Claude as the reranker. The gate
prints what the reranker's calls cost. A Voyage key comes from MongoDB Atlas (AI Model APIs, then Create model API
key); no database is needed. A new key allows 3 requests a minute, so the gate embeds all 30 questions in one request,
and waits and tries again when Voyage answers "429 Too Many Requests". Rate limits are a production fact too: design
for them before the first busy day.

```bash
DESK_EMBED=voyage DESK_SEARCH=vector uv run evals.py --only retrieval
DESK_EMBED=voyage DESK_MODEL=claude DESK_SEARCH=rerank uv run evals.py --only retrieval
```

## What the numbers say

The free models and the paid ones are close on every row, and the cheapest isn't the worst: OpenAI's small model puts
the right article first less often (26 of 30) than embeddinggemma running locally (29 of 30), though it always gets it
into the top 3. On this desk the paid models bought speed, not accuracy: Claude reranks in half a second where Gemma
through Ollama takes ten. That's worth knowing before you pay for quality you could measure for free.

Vector search alone wins, and adding BM25 makes it worse. That's the opposite of the usual advice, so read the misses.
"Can I return a candle I already lit?" has no word in common with "Items you cannot return", so BM25 ranks other
articles above it. Fusion gives BM25's list the same vote as the vector list, and its wrong answers pull the right
article down.

Hybrid search earns its place when questions carry exact words a vector blurs: product codes, order numbers, names, a
rare term only one article uses. A help centre of 34 short sections, asked in everyday words, has almost none of
those. A catalogue of 4,000 products would. The rule from section 3 still holds: keep a search step only if it
improves the results on questions you didn't tune on. The `held out` count in the gate line is those questions.

A model reranker costs a call on every question. Here it wins back three of the four questions fusion lost, and it
still can't beat a first stage that already finds it. Gemma's ten seconds is also more than the desk's whole budget
for a reply (8 seconds, in `data/budget.json`). Haiku's half second fits.

## On Azure and AWS

In production you rarely write fusion yourself. A managed search service runs the same stages behind one query, and
knowing what they are is what lets you read its settings and its results.

| Stage you built | Azure AI Search (Foundry IQ) | AWS |
|---|---|---|
| BM25 | full-text search, the default ranking | Amazon OpenSearch Service, text queries |
| Vector search | vector fields and vector queries | OpenSearch k-NN; Bedrock Knowledge Bases with `SEMANTIC` search |
| Fusion | a [hybrid query](https://learn.microsoft.com/azure/search/hybrid-search-ranking), fused with RRF | Bedrock Knowledge Bases with `HYBRID` search (on an OpenSearch Serverless store with a filterable text field) |
| Model reranker | the [semantic ranker](https://learn.microsoft.com/azure/search/semantic-search-overview), Microsoft's own model over the top 50 | a [reranking configuration](https://docs.aws.amazon.com/bedrock/latest/APIReference/API_KnowledgeBaseVectorSearchConfiguration.html) with a Bedrock reranking model |
| The retrieval check in the gate | yours to write: neither service grades itself | yours to write |

Both bill for the reranker by use, and the semantic ranker has a free monthly allowance. Microsoft's own guidance
matches what this desk found: pure vector search is enough "over a small homogeneous corpus (FAQ retrieval over a few
thousand answers)", and hybrid is the right default for mixed real-world queries ([hybrid search
guidance](https://learn.microsoft.com/azure/horizondb/ai/hybrid-search)).

## Make the gate hold the line

The gate fails when the right article is in the top 3 for fewer than 75% of the questions (`retrieval_min_top3` in
`data/budget.json`). BM25 clears it at 77%. Once you've picked a search, raise the floor to just under what it scores,
so a later change that breaks search fails the gate before a customer sees it.

## Try it

- Add five questions to `data/retrieval.jsonl` from tickets you'd expect at a real shop, with `"split": "held-out"`.
  Run all four searches. Does the order change?
- Add a question that names something only one article mentions, such as "Is Mastercard fine?". Which search gets
  it right first?
- Change the fusion so the vector list counts twice as much as BM25's. Measure it on the dev questions, then check the
  held-out ones.
