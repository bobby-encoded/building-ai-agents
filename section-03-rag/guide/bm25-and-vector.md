# BM25 and vector search, side by side

Part of [section-03-rag](../README.md).

`--compare` runs one question through each search on its own. Two questions show why hybrid runs both:

```
Question: Is my order refundable?
Index:    33 chunks from 9 articles, embedder hashed-trigram-512

BM25 (exact words):
  1  7.0921  shipping.md#Tracking your order
  2  0.6835  shipping.md#Shipping costs
  3  0.6527  payments.md#When you are charged
  4  0.6120  international.md#International delivery times
  5  0.5847  returns.md#How to start a return

Vector (hashed-trigram-512):
  1  0.3883  refunds.md#Refund amount
  2  0.3251  refunds.md#Who approves refunds
  3  0.2768  refunds.md#Damaged items
  4  0.2618  warranty.md#Making a warranty claim
  5  0.2581  shipping.md#Shipping costs

Hybrid (both, fused with RRF):
  1  0.0315  shipping.md#Shipping costs
  2  0.0311  shipping.md#Tracking your order
  3  0.0305  refunds.md#Refund amount
  4  0.0301  warranty.md#Making a warranty claim
  5  0.0298  refunds.md#Who approves refunds
```

No article contains the word "refundable", and BM25's stemmer only strips plain endings like "-s", "-ed" and "-ing", so
BM25 never finds a refund chunk. The vector side shares the trigrams of "refund" and puts three refund chunks on top.
That's sub-word matching, not meaning: the stand-in embedder still can't tell that "money back" means "refund" (real
embeddings can). Now the other way round: for "When does my money back hit my card?", BM25 puts
`refunds.md#Refund timing` first on the exact words "card" and "back", and vector search puts
`payments.md#When you are charged` first. In both cases hybrid keeps a good chunk in the top 3, but not first. Fusion
keeps both searches' finds in the list; putting the best one on top is the reranker's job.

BM25 here isn't the bare formula. It has its own tokeniser, the way a search engine's English analyser does: a
stopword list that keeps "long", "take" and "much" (they carry the question in "how long does delivery take" and "how
much is express shipping"), a light stemmer so "takes" matches "take" and "washed" matches "wash", and the section
heading counted as a second field with twice the weight, like `title^2` in Elasticsearch. Why its own? The
embedder's tokeniser throws "long" and "take" away, so with it "How long does delivery take?" becomes the single word
"delivery", which is in eight sections, and the shortest one, `returns.md#Return window`, wins. With its own
tokeniser BM25 puts `shipping.md#Delivery times` first:

```
uv run main.py --compare "How long does delivery take?"
BM25 (exact words):
  1  10.2590  shipping.md#Delivery times
  2  8.7760  international.md#International delivery times
```

Hybrid still ranks it 2nd, because the stand-in vector side only sees "delivery" and likes `Tracking your order`. The
offline rerank fixes that: it puts the candidates that hold the most of the question's key words first, and it lifts
dev recall@1 from 0.73 to 0.93 in the eval in the main README. It's a word count, so it only helps where the words match.
