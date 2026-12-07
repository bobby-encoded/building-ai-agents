# Running on real models

Part of [section-03-rag](../README.md).

## Setup

`--local` needs [Ollama](https://ollama.com) running and a model pulled once:
`ollama pull gemma4:e4b-it-q4_K_M` (about 6.6 GB, with tool support; any chat model works). It reranks,
answers and rewrites with that model on your machine, for free, so nothing leaves your machine. It keeps the
offline embeddings unless you also set `LOCAL_EMBED_MODEL` to a local embedding model:
`ollama pull embeddinggemma` once (about 620 MB), then `LOCAL_EMBED_MODEL=embeddinggemma uv run main.py --local ...`.
Change the chat model with `LOCAL_MODEL`, or the server with `LOCAL_BASE_URL` (default
`http://127.0.0.1:11434/v1`; LM Studio and vLLM speak the same API). The first call loads the model and can
take half a minute.

`--agent` builds on section 1: it reuses section 1's loop types, models and `execute` (Python puts
`section-01-checks-in-code/python` on the import path; C# compiles those files in), so `--agent --local` and
`--agent --live` use the same local and Claude models you met there.

`--live` needs `ANTHROPIC_API_KEY`. It also switches to real embeddings if you set `VOYAGE_API_KEY` (or
`OPENAI_API_KEY`) in `.env`. Without one of those, live mode keeps the offline embeddings and says so on
the `Index:` line. Model IDs come from `CLAUDE_MODEL` (answers) and `CLAUDE_FAST_MODEL` (reranking and
query rewriting). `--rewrite` works with `--live` and `--eval` too: `--live --eval` asks the fast model to
rewrite every golden question, which is two extra calls per question.

## A local model reranks and answers

With `--local`, a real model reranks the 8 fused candidates and the output shows where each one was before.
A run of `gemma4:e4b-it-q4_K_M` on 2026-12-06, `uv run main.py --local "My pour-over set arrived chipped"`
(offline embeddings; a local model's output varies run to run):

```
Retrieved (hybrid BM25 + vector, fused with RRF):
  1  0.0328  warranty.md#What the warranty does not cover
  2  0.0315  returns.md#Items you cannot return
  3  0.0310  international.md#International returns
  4  0.0301  refunds.md#Damaged items
  5  0.0299  exchanges.md#How an exchange works
  6  0.0299  returns.md#Return postage
  7  0.0291  international.md#International delivery times
  8  0.0286  international.md#Customs and import duties

Reranked by gemma4:e4b-it-q4_K_M, top 5 of 8:
  1  was 4  refunds.md#Damaged items
  2  was 6  returns.md#Return postage
  3  was 1  warranty.md#What the warranty does not cover
  4  was 2  returns.md#Items you cannot return
  5  was 3  international.md#International returns

Answer:
If your ceramic pour-over set arrived chipped, you are entitled to a full refund within 30 days of delivery because the item was damaged in transit [refunds.md#Damaged items]. You should send a photo of the damage and your order number to support. You do not need to send the broken item back [refunds.md#Damaged items]. Return postage is free for damaged items [returns.md#Return postage].

Citations: 3 checked, all point at retrieved chunks
```

"Chipped" isn't in the articles, so retrieval put the dishwasher warning first. The model moved `Damaged items` from
4th to 1st and pulled `Return postage` up from 6th. A small model can also drop part of a citation, writing
`[Refund timing]` instead of `[refunds.md#Refund timing]`. The check catches that: "Citations: none, but the answer
isn't "I don't know": treat it as uncited". A small local model follows the citation format less reliably
than a large one, which is exactly why the check is code and not trust.

## The eval on real models

The same eval on real models, all on this machine: Gemma 4 reranks and writes the rewrites, and
`embeddinggemma` embeds. A run of `gemma4:e4b-it-q4_K_M` with `embeddinggemma` on 2026-12-06,
`LOCAL_EMBED_MODEL=embeddinggemma uv run main.py --local --eval` (about 5 minutes on an M-series Mac; the rewrites
and the rerank vary run to run):

```
Golden set: 15 dev questions + 5 held out   embedder: ollama:embeddinggemma   k=5
            (and 1 with no answer in the articles: no right chunk to rank, so retrieval as a tool scores it)
Reranker:   local: gemma4:e4b-it-q4_K_M
Rewriter:   local: gemma4:e4b-it-q4_K_M

Dev set: the questions you look at and tune on (the phrase table was written from these)
method                recall@1  recall@5    MRR
vector                    0.93      1.00   0.97
bm25                      0.73      0.93   0.82
hybrid                    0.87      0.93   0.90
hybrid + rerank           0.93      0.93   0.93
hybrid + multi-query      0.80      1.00   0.85
hybrid + HyDE             0.93      0.93   0.93

Hybrid misses at rank 1: 2
  "My tracking has not changed for a week"  wanted shipping.md#Lost parcels, got shipping.md#Tracking your order
  "Can I send back a mug I just did not like?"  wanted returns.md#Return window, got returns.md#Return postage

Held-out set: 5 questions nobody tuned on (one question moves recall by 0.20)
method                recall@1  recall@5    MRR
hybrid                    1.00      1.00   1.00
hybrid + rerank           1.00      1.00   1.00
hybrid + multi-query      0.80      0.80   0.80
hybrid + HyDE             1.00      1.00   1.00

Rewrites: keep one only if it beats plain hybrid on the held-out set. Each costs a model call per question.
  multi-query  dev      DROP  recall@5 0.93 → 1.00, MRR 0.90 → 0.85: worse than plain hybrid on at least one metric
               held out DROP  recall@5 1.00 → 0.80, MRR 1.00 → 0.80: worse than plain hybrid on at least one metric
  HyDE         dev      KEEP  recall@5 0.93 → 0.93, MRR 0.90 → 0.93 (rank 1: fixes 1, breaks 0)
               held out DROP  no change on recall@k or MRR: an extra model call for nothing
```

Real embeddings change the picture more than anything else in this section. The vector row goes from MRR 0.75 to
0.97 on dev, hybrid finds all 5 held-out questions first, and "How long does delivery take?" is no longer a miss: the
embedder knows delivery questions are about delivery times. On top of that, Gemma's rerank fixes one dev question
(MRR 0.90 to 0.93) and has nothing left to fix on held out. Multi-query finds one more dev question in the top 5 but
ranks others lower (MRR 0.90 to 0.85), and costs one held-out question (1.00 to 0.80). HyDE helps one dev question
and nothing held out. So with a good embedder the verdict is DROP for both rewrites. With 5 held-out questions, one
question moves a score by 0.20, so a single run is a hint, not proof. Run the eval with the embedder and model
you'll actually use, more than once, before you decide.
