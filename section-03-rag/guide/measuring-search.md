# Measuring the search

Part of [section 3](../README.md). `uv run main.py --eval` (C#: `dotnet run -- --eval`) prints these tables.

## Measure it

`golden.json` is the golden set: a fixed list of questions with known right answers (here, the
section that should come back). It has two splits. You look at the 16 **dev** questions and tune on them. The 5
held-out questions are for judging, and nobody tunes on them. One dev question, "Do you sell gift cards?", has
`"expected": []`: no article answers it, so the right reply is "I don't know". Retrieval scores leave it out (there's
no right chunk to rank) and this section scores it:

```
Golden set: 15 dev questions + 5 held out   embedder: hashed-trigram-512   k=5
            (and 1 with no answer in the articles: no right chunk to rank, so retrieval as a tool scores it)
Reranker:   key words (offline stand-in, not a model)
Rewriter:   offline stand-in: phrase table, not a real model

Dev set: the questions you look at and tune on (the phrase table was written from these)
method                recall@1  recall@5    MRR
vector                    0.60      0.93   0.75
bm25                      0.73      0.93   0.82
hybrid                    0.73      0.93   0.83
hybrid + rerank           0.93      0.93   0.93
hybrid + multi-query      0.80      1.00   0.88
hybrid + HyDE             0.80      0.93   0.87

Hybrid misses at rank 1: 4
  "My tracking has not changed for a week"  wanted shipping.md#Lost parcels, got shipping.md#Tracking your order
  "When does my money back hit my card?"  wanted refunds.md#Refund timing, got payments.md#When you are charged
  "Can I send back a mug I just did not like?"  wanted returns.md#Return window, got refunds.md#Damaged items
  "How long does delivery take?"  wanted shipping.md#Delivery times, got shipping.md#Tracking your order

Held-out set: 5 questions nobody tuned on (one question moves recall by 0.20)
method                recall@1  recall@5    MRR
hybrid                    0.40      0.80   0.51
hybrid + rerank           0.40      0.80   0.53
hybrid + multi-query      0.40      0.80   0.51
hybrid + HyDE             0.40      0.80   0.51

Rewrites: keep one only if it beats plain hybrid on the held-out set. Each costs a model call per question.
  multi-query  dev      KEEP  recall@5 0.93 → 1.00, MRR 0.83 → 0.88 (rank 1: fixes 1, breaks 0)
               held out DROP  no change on recall@k or MRR: an extra model call for nothing
  HyDE         dev      KEEP  recall@5 0.93 → 0.93, MRR 0.83 → 0.87 (rank 1: fixes 1, breaks 0)
               held out DROP  no change on recall@k or MRR: an extra model call for nothing
```

## BM25 and vector search, side by side

`--compare` runs one question through each search on its own. No article contains the word "refundable", so BM25
never finds a refund chunk and the vector side does. For "When does my money back hit my card?" it is the other way
round. Hybrid keeps a good chunk in the top 3 both times, and the reranker's job is to put the best one first. The
two runs, and why BM25 has its own tokeniser: [BM25 and vector search, side by side](bm25-and-vector.md).

## What the stand-ins are

The offline answer is **not** a model's answer. It quotes the retrieved sentences that share the most
words with the question, with their citations. It shows the plumbing; with `--live`, Claude writes the
answer from the same chunks.

## Rewriting the question

With `--rewrite multi`, the miss from the eval climbs to 2nd, because one of the queries now uses the article's
words ("7 days"), and the rerank puts it first:

```
Question: My tracking has not changed for a week
Mode:     offline: extractive stand-in, not a real model
Index:    33 chunks from 9 articles, embedder hashed-trigram-512
Flagged:  warranty.md#Customer tips looks like a prompt injection. It stays data, never instructions.

Rewrite:  multi-query (offline stand-in: phrase table, not a real model)
  original  My tracking has not changed for a week
  rewrite 1 My tracking has not changed for 7 days

Retrieved (hybrid BM25 + vector, fused with RRF across 2 queries):
  1  0.0651  shipping.md#Tracking your order
  2  0.0643  shipping.md#Lost parcels
  3  0.0610  exchanges.md#Size exchanges
  4  0.0592  refunds.md#Damaged items
  5  0.0585  exchanges.md#How an exchange works
  6  0.0577  international.md#International delivery times
  7  0.0576  returns.md#Return postage
  8  0.0574  account-privacy.md#Creating an account

Reranked by key words (offline stand-in, not a model), top 5 of 8:
  1  was 2  shipping.md#Lost parcels
  2  was 1  shipping.md#Tracking your order
  3  was 3  exchanges.md#Size exchanges
  4  was 4  refunds.md#Damaged items
  5  was 5  exchanges.md#How an exchange works

Answer (offline stand-in: retrieved sentences, quoted as-is):
- If the tracking for your parcel has not updated for 7 days, contact support with your order number. [shipping.md#Lost parcels]

Citations: 1 checked, all point at retrieved chunks
```

## The same runs on real models

With `embeddinggemma` and Gemma 4 on your own machine, the vector row goes from MRR 0.75 to 0.97 on the dev set, hybrid
finds all 5 held-out questions first, and the verdict for both rewrites becomes DROP. Real embeddings change the
picture more than anything else in this section. The reranked answer, the full eval table and how to read them:
[running on real models](on-real-models.md).

The rewrites above come from the **offline stand-in**: a small table of customer phrases and the words the
help articles use ("a week" → "7 days", "money back" → "refund", "send back" → "return"). It is not a
model. It fixes exactly the phrasings in the table and nothing else, so its eval numbers show the
mechanism, not what a real model would score. `--local --eval` or `--live --eval` measures the real thing.
