# Which search would you keep at the desk?

Ask “Do you sell gift cards?” in section 3. The only useful clue is a rule about returning them. You
can't tell whether the shop sells them. In section 16, open the last paragraph of
[Payments](../../section-16-capstone/data/articles/payments.md). Now you can answer.

## 1. Change the search and keep the desk still

From the course root, run either version. Both use the capstone articles and the same [12 tickets](cases.tsv).
Use the runtime versions in the course. The lab uses the standard libraries and makes no model calls.

```sh
(cd labs/desk/python && python3 -B lab.py)
(cd labs/desk/csharp && dotnet run)
```

The desk uses BM25, a way of ranking passages by the words in the question. Hybrid search combines
word matches with the position of each passage in a vector search. The offline vectors count groups
of three characters. Reranking gives the eight candidates a second look using word overlap.

The lab calls the capstone's Library and section 3's SearchIndex. All three paths see the same cleaned
sections. They use the desk's rule that at least half the distinct keywords must be present, then the
same sentence picker. Read the result after the second vertical bar. A dash means the desk held the reply.

| 21 December 2026, offline | Expected source and phrase | Other reply | Needed a person | Correctly declined |
|---|---:|---:|---:|---:|
| Desk | 8 | 0 | 1 | 3 |
| Hybrid | 7 | 0 | 2 | 3 |
| Hybrid with reranking | 8 | 0 | 1 | 3 |

Find `cash`. Hybrid search chose the account signup article for “When will my money be back in my
account?” Reranking recovered the refund paragraph. The desk found it on the first try. I'd leave
the desk alone on this evidence. Try `parcel` before you change the index. Two searches found the right
article and the word check still stopped the reply.

Add `--time` in Python or `-- --time` after `dotnet run`. The lab repeats the set 30 times and prints the
95th percentile, the time at or below which 95% of lookups finished. This excludes startup and indexing.
All three designs spend zero on model calls here. A hosted experiment needs actual billed usage. Divide
total spend, including retries and failed requests, by the number of tickets a reviewer marked resolved.
If none were resolved, report that separately.

## 2. Check the grader

Before opening [the second set](reserve.tsv), write down which design you would use and why.

```sh
(cd labs/desk/python && python3 -B lab.py --reserve)
(cd labs/desk/csharp && dotnet run -- --reserve)
```

On 21 December the desk and the reranked search each matched 6 of 10, missed 2 and declined 2.
Hybrid matched 5, missed 2, escalated 1 and declined 2. Look at two misses.

* For r07 the desk said to contact support. Read both sentences in
  [Lost parcels](../../section-16-capstone/data/articles/shipping.md). The customer asked what happens, and the
  answer is both: contact support, then a replacement or a full refund. So the case asks for both facts (the
  `fact` column takes several, split by `; `). The desk answers with one sentence, so it can't pass a question
  whose answer spans two. That's a limit of the desk, not of the search.
* For r09 every design answered a question about engraving with a sentence about gift cards. No
  article mentions engraving, so the right reply is to decline. The desk keeps a section when it matches half
  the question's key words. "Can you engrave a gift?" has two, `engrave` and `gift`, and the gift cards
  section matches `gift`. The word that matters matched nothing, and the rule can't tell. A true statement can
  still be useless. Try a rule that declines when a key word appears in no article, and run both sets again to
  see what else it changes.

Score the reply before reading the machine label. For each claim mark supported, contradicted or
missing evidence. Record whether it answers the question and whether each citation supports the claim
beside it. Have a second reader grade the disagreements. Keep these examples for regression tests.
Once you've used them to change the code, collect fresh tickets for the next comparison.

## 3. Read the row that crosses a page

Open [the supplier sheet](supplier.pdf). Cover page two and find the capacity of KTL-840.
The next model is KTL-848. Copying its capacity would give the customer a plausible wrong answer.

The remaining exercises use one Python driver for both implementations. It needs the local
`pdftotext` command with layout preservation. Build the C# lab first.

```sh
(cd labs/desk/csharp && dotnet build)
python3 -B labs/desk/operations.py
```

The driver reads the PDF, carries the partial row across the page boundary and checks the model,
capacity and page range. It rejects a missing second page and a duplicated sheet. Both search engines
must return KTL-840 first. The parser understands this supplier's text layout. An image scan needs a
separate text recognition step.

## 4. Change the return window with the cache warm

Ladle & Loom allows 30 days. The second shop allows 14. Ask both shops the same question, then ask
the first again. Each engine filters the passages before ranking. The driver checks every returned ID,
including lower ranked results. An unknown shop must receive an empty list.

Follow the event log printed by the driver. It creates a fresh temporary folder each run and keeps it
for inspection. The first update contains two conflicting policies. The next changes 30 days to 21.
Version 3 withdraws the first shop's articles. The driver switches back to version 2 and starts a fresh
search process. Check that the first reply after restart says 21 even though the cache is empty.

The log stores article snapshots and the active version. Search rebuilds the small index on a cache
miss. In a larger installation, build a second index under the new embedding model, compare both on
the same tickets, then switch the active version. Keep the previous index available for rollback.
The lab supplies a trusted shop ID. An application must get it from the authenticated session.

## 5. Follow a refund through a crash

Both engines receive 200 requests in a batch. Every fifth request has a simulated 90 ms rerank time
against a 40 ms budget. Both fall back to hybrid search 40 times. The printed 40 ms p95 comes from
the simulated clock. The elapsed time is measured separately. The driver also runs four processes at once, each serving 50 requests. That p95 measures
the actual round trip over local pipes, including the first cold lookup. It excludes network and
model latency. Run on the same machine before comparing timings.

Find T3141 in the same log. A local worker records a fictional payment of 4,295 cents and exits before
acknowledging it. A fresh worker reads the log and acknowledges the ticket without paying twice.
The driver fails if the sum changes. This covers sequential replay. Two workers can still race between
the read and the write. A payment service needs an atomic check on the operation ID.

The run on 21 December 2026 passed the PDF, isolation, rollback, restart and replay checks using isolated build output. The payment worker is shared. The Python and C# comparison covers retrieval.
