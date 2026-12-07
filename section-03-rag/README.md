# 3 · RAG with citations

Read with: [RAG with citations](https://bobbyencoded.com/blog/2026/12/06/building-ai-agents-03-rag)

## Look it up before you answer

Ask a model about your shop's policies and it answers confidently from nothing. Retrieval fixes that: search your own
documents, give the model only what you found, and make it cite the passage behind every sentence. Code can check that
every citation points at a passage you gave it. Whether the sentence says what the passage says is a second check,
and the card refund example below shows why you need both.

## Customers don't say "refund timing"

Ladle & Loom's help centre has nine articles, and customers never use their words: they write "when does my money back
hit my card?" when the article says "refund timing". This section finds the right article anyway, answers from it with
a citation, and says "I don't know" when nothing fits.

## The search you build

The support agent from Section 1 knew one policy because it was hard-coded in a tool. Real shops have a
help centre. In this section you build retrieval over the shop's help articles ([`docs/`](docs/)), so
every answer comes from a real article and cites the exact section it came from:
`[refunds.md#Damaged items]`. Then you deal with the two things a fixed pipeline gets wrong: articles that
change under the index, and a first search that misses, where the agent should search again or say "I don't know".

```
docs/*.md ─► chunk by ## heading ─► embed ─┬─► vector search ─┐
                                           └─► BM25 search ───┴─► fuse (RRF) ─► rerank ─► answer + [citations]
                                                                                       └─► check every citation
```

| Topic | Files |
|---|---|
| Chunking by headings: the unit you retrieve and cite, and re-indexing an article that changed (`--reindex`) | `python/ingest.py`, `csharp/Ingest.cs` |
| Embeddings: an offline stand-in and the real thing | `python/embed.py`, `csharp/Embeddings.cs` |
| Keyword search (BM25 with its own tokeniser and a heading boost), vector search, and fusing them with Reciprocal Rank Fusion (`--compare`) | `python/search.py`, `csharp/Search.cs` |
| Reranking: a key-word stand-in offline, a real model with `--local` or `--live` | `python/search.py`, `python/answer.py`, `csharp/Search.cs`, `csharp/Answer.cs` |
| Grounded answers that cite their source, and documents as data | `python/answer.py`, `csharp/Answer.cs` |
| Measuring retrieval: recall@k and MRR | `python/evaluate.py`, `csharp/Evaluate.cs`, `golden.json` |
| Query rewriting: multi-query and HyDE, tuned on a dev set, kept only if the held-out set improves | `python/rewrite.py`, `csharp/Rewrite.cs` |
| Retrieval as a tool: the agent searches, a grade checks, it may search again (`--agent`) | `python/agentic.py`, `csharp/Agentic.cs` |

Tests for every lesson: `python/tests.py`, `csharp/Tests.cs` (same tests, same names).

## Run it

```bash
# Python
cd section-03-rag/python
uv run main.py                                            # offline: default question
uv run main.py "Do you take PayPal?"
uv run main.py --compare "Is my order refundable?"        # BM25, vector and hybrid side by side
uv run main.py --eval                                     # recall@k and MRR over golden.json, with and without rewriting
uv run main.py --rewrite multi "My tracking has not changed for a week"   # multi-query rewriting
uv run main.py --rewrite hyde "When does my money back hit my card?"      # HyDE
uv run main.py --reindex                                  # an article changes: re-index only that file
uv run main.py --agent "My parcel never showed up"        # retrieval as a tool
uv run main.py --agent --eval                             # three designs compared on golden.json
uv run tests.py
uv run main.py --local "My pour-over set arrived chipped" # a local model reranks and answers: free, no key
uv run main.py --live "My pour-over set arrived chipped"  # real Claude reranks and answers

# C#
cd section-03-rag/csharp
dotnet run
dotnet run -- "Do you take PayPal?"
dotnet run -- --compare "Is my order refundable?"
dotnet run -- --eval
dotnet run -- --rewrite multi "My tracking has not changed for a week"
dotnet run -- --rewrite hyde "When does my money back hit my card?"
dotnet run -- --reindex
dotnet run -- --agent "My parcel never showed up"
dotnet run -- --agent --eval
dotnet run -- --test
dotnet run -- --local "My pour-over set arrived chipped"
dotnet run -- --live "My pour-over set arrived chipped"
```

`--local` (a free model on your machine) and `--live` (Claude) need a little setup first: [running on real
models](guide/on-real-models.md).

### What you see offline

Offline, both languages print exactly the same output:

```
Question: My order arrived cracked. Can I get a refund?
Mode:     offline: extractive stand-in, not a real model
Index:    33 chunks from 9 articles, embedder hashed-trigram-512
Flagged:  warranty.md#Customer tips looks like a prompt injection. It stays data, never instructions.

Retrieved (hybrid BM25 + vector, fused with RRF):
  1  0.0318  refunds.md#Damaged items
  2  0.0318  refunds.md#Refund timing
  3  0.0318  refunds.md#Refund amount
  4  0.0317  refunds.md#Who approves refunds
  5  0.0308  shipping.md#Tracking your order
  6  0.0301  international.md#Customs and import duties
  7  0.0298  shipping.md#Lost parcels
  8  0.0294  returns.md#Return postage

Reranked by key words (offline stand-in, not a model), top 5 of 8:
  1  was 1  refunds.md#Damaged items
  2  was 6  international.md#Customs and import duties
  3  was 8  returns.md#Return postage
  4  was 2  refunds.md#Refund timing
  5  was 3  refunds.md#Refund amount

Answer (offline stand-in: retrieved sentences, quoted as-is):
- Items damaged in transit get a full refund within 30 days of delivery, whether they arrived cracked, broken or dented. [refunds.md#Damaged items]
- If you refuse a parcel at customs, it comes back to us and we refund the order total once it arrives. [international.md#Customs and import duties]
- For change-of-mind returns you pay the return postage yourself, and we refund the order total once the item arrives back with us. [returns.md#Return postage]

Citations: 3 checked, all point at retrieved chunks
```

The rerank moved two chunks up from 6th and 8th because they hold more of the question's words
("order", "arrived", "refund"). That's what a word count does: it got `Damaged items` right and dragged in two
lines a reader would skip. A real model reranks by meaning, which is why `--local` and `--live` use one.

### When an article changes

Re-index only the file that changed: drop all its old chunks, then add the new ones, so an old answer can't linger.
Each chunk carries a short hash of its text, so a citation names the exact version it came from. `--reindex` shows
it on a copy of the articles: [when an article changes](guide/updating-articles.md).

### Measure it

`golden.json` holds 16 questions you tune on and 5 held out that nobody tunes on. `--eval` scores each search on
recall@1, recall@5 and MRR. Offline, on the dev questions, hybrid search puts the right section first 73% of the time
and the reranked shortlist 93%; on the five held-out questions every variant scores the same at rank 1. The tables,
what the stand-ins are, query rewriting (multi-query and HyDE) and the same runs on real models:
[measuring the search](guide/measuring-search.md).

## Retrieval as a tool

The last part turns search into a tool the agent calls, `search_help_articles(query)`, with a cap of two searches
and a grade in code. It compares three designs (always retrieve once, let the agent decide, retrieve once and allow
one more search) and grades each answer twice: did it cite a source search returned, and is the card refund timing
right. Offline all three tie at 14 of 21; on Gemma 4 they scored 20, 21 and 21 of 21. The outputs, the misses worth
reading and why a right source can still carry a wrong answer: [retrieval as a tool](guide/retrieval-as-a-tool.md).

## How it works

Chunk along the headings and keep the heading as the citation; clean the corpus; use one embedder per index; fuse
ranks, not scores; rerank a shortlist; check every citation in code; treat documents as data; measure retrieval on
its own, tuned on one set and judged on another. Each choice, and why: [how it works](guide/how-it-works.md).

## What we chose for nine articles

| Decision | Why |
|---|---|
| Split articles at their own headings, and keep the heading path with each chunk | The heading becomes the citation, and a short line still knows which topic it belongs to |
| Search with BM25 and vectors together, and fuse the ranks, not the scores | BM25 finds exact rare words, vectors find near matches, and their scores are on different scales |
| Rerank a shortlist of 8 before the top 5 go to the model | Fusion keeps the good chunks in the list. Putting the best one first is a separate job |
| Check each supplied citation against the retrieved chunks and flag a reply with no sources | A model can invent a citation as easily as an answer |
| "I don't know" is a correct answer | When no article covers the question, a confident reply is the failure |
| Retrieved text is data, wrapped in `<document>` tags, never instructions | An article can carry a planted instruction |
| Retrieval is measured on its own, on a dev set and a held-out set | If the right chunk never comes back, no prompt can fix the answer, and numbers you tuned on flatter you |
| A query rewrite stays only if it beats plain hybrid search on the held-out questions | Each rewrite costs a model call on every question |
| When an article changes, drop all its old chunks first | An old answer must not linger beside the new one |

One step past this is late interaction, where every word of the question is compared with every word of a chunk
instead of one vector against one vector ([ColBERT](https://arxiv.org/abs/2004.12832) is the well-known version). It
ranks better and costs much more to store. Try it when your own eval shows the reranker missing the right chunk.

## When you can skip the search

- A small, stable set of documents. If the whole help centre fits in the prompt (a few thousand tokens)
  and changes rarely, put it all in the system prompt and cache it. No index, no retrieval misses.
- Questions about live data. "Where is order 2718?" isn't in any article. That's a tool call (section
  1), not retrieval.
- Rewriting and reranking by default. Each is a model call on every question. Add them when the eval
  on your own questions says they help, not before.
- Letting the agent decide whether to search, when nearly every question needs the articles. Run the first
  search in code and let the agent search again, and measure what the second searches cost with your model.

## Try it

1. Run `--compare` on "Can I swap my duvet cover for a bigger size?" and on "Is crypto accepted?". Which
   search gets each one, and why?
2. Add a dev question in a customer's own words that the hybrid search misses (`"split": "dev"` in
   `golden.json`), run `--eval`, then add a line to the phrase table in `rewrite.py` / `Rewrite.cs` that fixes it.
   Did the dev score go up? Did the held-out score move at all?
3. Run `--local` on the same question three times. Does the rerank order change? Does the answer?

## On Azure and AWS

You built this by hand so you know what it does. In a cloud account, these do the same job
(checked 2026-12-06; names change, so check the link):

| Built here | Azure | AWS |
|---|---|---|
| Hybrid search, reranking, cited answers | [Foundry IQ](https://learn.microsoft.com/en-us/azure/foundry/agents/concepts/what-is-foundry-iq) (Azure AI Search is now Foundry IQ): keyword, vector and hybrid queries, semantic reranking, answers with citations. API GA, portal still preview | [Bedrock Managed Knowledge Base](https://docs.aws.amazon.com/bedrock/latest/userguide/knowledge-base.html): managed ingestion, [reranking](https://docs.aws.amazon.com/bedrock/latest/userguide/rerank.html), citations |
| The index you host yourself | a Foundry IQ index | [S3 Vectors](https://docs.aws.amazon.com/AmazonS3/latest/userguide/s3-vectors.html) (has hybrid search) or OpenSearch Serverless, with a customer-managed knowledge base |

What stays yours on any cloud: the golden questions, recall@k on a held-out set, and saying "I don't know"
when nothing matches.

Next: [section 4, instructions](../section-04-instructions/README.md).
