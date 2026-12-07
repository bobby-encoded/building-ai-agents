# Retrieval as a tool

Part of [section 3](../README.md). `uv run main.py --agent --eval` (C#: `dotnet run -- --agent --eval`).

## Retrieval as a tool

Everything else in [section 3](../README.md) is a fixed pipeline: code searches once and the model answers from
whatever came back. When that first search misses, you get "I don't know", or an answer from the wrong article. this
section turns the search into a tool, `search_help_articles(query)`, inside a loop shaped like section 1's (it reuses
section 1's types, models and `execute`, so a search that throws still becomes an error result). Two rules keep it on
a short leash:

- A cap. Two searches per question. A third gets "No search: the limit is 2", and the model has to answer from
  what it has or say "I don't know".
- A grade, in code. After each search the tool checks whether the top article holds at least half the query's
  key words and says "good" or "weak" in the result. Key words are BM25's words: stemmed, and with "long"
  and "take" kept. Weak means: search again with the words a help article would use, or stop. It's a cheap first
  check that can't tell meaning from words, not a judge.

The tool searches the same way as the pipeline: hybrid, then the key-word rerank over the top 8, then the top 5.

Why BM25's words: with the embedder's stopword list, "How long does delivery take?" shrinks to one key word,
"delivery", and any section that mentions delivery grades "good", including the return window. With BM25's words
it's three key words, and a section has to hold two of them.

Offline, a scripted searcher plays the model: it always searches first, and on a weak grade it rewrites the question
with the phrase table. It's labelled in the output.

```
Question: My parcel never showed up
Mode:     offline stand-in: scripted searcher, not a real model
Design:   agent decides (search_help_articles, at most 2 searches)

→ tool_use  search_help_articles {"query":"My parcel never showed up"}
← result    top shipping.md#Lost parcels. Grade: weak (1 of 3 key words in the top article).
→ tool_use  search_help_articles {"query":"My parcel lost parcel"}
← result    top shipping.md#Lost parcels. Grade: good (2 of 2 key words in the top article).

Answer:
- If the tracking for your parcel has not updated for 7 days, contact support with your order number. [shipping.md#Lost parcels]
- We open a claim with the carrier and send you a replacement or a full refund, whichever you prefer. [shipping.md#Lost parcels]
- The customer pays any customs charges when the parcel arrives in their country. [international.md#Customs and import duties]

Citations: 3 checked, all point at searched chunks
Cost:     2 searches, 3 model calls, about 1,897 tokens in (estimated: the stand-in has no real counts)
```

### The right source can still carry the wrong answer

A customer asks when their card refund will land. Picture this reply:

```
Card refunds take 24 hours. [refunds.md#Refund timing]
```

The citation is real, search returned it, and it's the article the golden set expects. Every check so far passes it.
Open the article and it says 5-7 business days. A citation tells you where to look. It doesn't tell you the model read
it right.

So `--agent --eval` keeps two scores apart. The first asks about sources. An answer is a match when it cites at least
one expected passage and every passage it cites came back from search. Citing a second article that search returned
is fine, because a good answer often needs two. Citing one that search never returned is a miss, and so is any extra
text after "I don't know". On the gift-card question only a plain "I don't know" counts.

```
Retrieval as a tool: 21 golden questions (16 dev + 5 held out), top 5 per search
Model:    offline stand-in: scripted searcher, not a real model

design                              match   I don't know    miss   searches   model calls   tokens in
always retrieve once                14/21              5       2         21            21       9,034
agent decides                       14/21              5       2         22            43      18,975
retrieve once, may search again     14/21              5       2         22            22      13,224
Card timing (separate from source or refusal matches): always retrieve once: review; agent decides: review; retrieve once, may search again: review

Matches on the 5 held-out questions: always retrieve once 2/5; agent decides 1/5; retrieve once, may search again 1/5
Most source or refusal matches, breaking ties by calls: always retrieve once
Plumbing only: the searcher is scripted, so this table checks the wiring, not which design is better.
```

All three designs tie at 14 because the searcher is scripted, so offline this table checks the plumbing only. The
second search turned "My parcel never showed up" into a match (the phrase table swaps in "lost parcel"), and it turned
a match into "I don't know" on "I need a larger duvet cover than the one I bought": the first search found
`exchanges.md#Size exchanges`, graded it weak (2 of 5 key words), and the table had nothing better to search with.
A grade that only counts words can stop a good answer as easily as a bad one.

Two of the misses are worth reading. "Can I send back a mug I just did not like?" goes to `Damaged items`, because it
shares "send" and "back" with it. "Do you sell gift cards?" goes to `returns.md#Items you cannot return`, which says
gift cards can't be returned. The grade calls it good (2 of 3 key words): a word check can't see that "sell" is the
point of the question.

The second score is the card timing line, and it's a fact check on one question. A small rule knows the policy's
wording and the 24-hour mistake. Anything else goes to review. Offline all three designs land there, and rightly so:

```
- A card refund reaches your account 5-7 business days after we issue it. [refunds.md#Refund timing]
- PayPal refunds usually arrive within 2 business days. [refunds.md#Refund timing]
- Items damaged in transit get a full refund within 30 days of delivery, whether they arrived cracked, broken or dented. [refunds.md#Damaged items]
```

The first line is right. The other two are true and cited, but the customer didn't ask about PayPal or broken mugs.
Code can check facts it can read, like amounts and time limits. For everything else someone reads the answer next to
its source. That's why the rule covers one question. Twenty rules like it would start pretending to understand
English.

Eval tools call this check faithfulness, or groundedness: does every claim in the answer appear in the source
it cites? The source score asks whether the model looked in the right place. Faithfulness asks whether it
repeated what it found there. A RAG system needs both. Past one rule, faithfulness takes a judge, and section 5
builds one and checks it against people.

### The same comparison on real models

Here is the same comparison on real models: `gemma4:e4b-it-q4_K_M` with `embeddinggemma`, run on 21 December 2026
with `LOCAL_EMBED_MODEL=embeddinggemma uv run main.py --agent --local --eval` (about 8 minutes on an M-series Mac; token
counts are real):

```
Retrieval as a tool: 21 golden questions (16 dev + 5 held out), top 5 per search
Model:    local: gemma4:e4b-it-q4_K_M (Ollama, on this machine)

design                              match   I don't know    miss   searches   model calls   tokens in
always retrieve once                20/21              0       1         21            21       8,508
agent decides                       21/21              0       0         22            43      19,706
retrieve once, may search again     21/21              0       0         41            41      30,714
Card timing (separate from source or refusal matches): always retrieve once: review; agent decides: review; retrieve once, may search again: review

Matches on the 5 held-out questions: always retrieve once 5/5; agent decides 5/5; retrieve once, may search again 5/5
Most source or refusal matches, breaking ties by calls: retrieve once, may search again
```

With a real embedder the first search is almost always right, so even the plain pipeline gets 20 of 21. Gemma also
gets the gift-card question right where the word-count grade couldn't: it searches "gift cards", the grade calls the
returns article good, and Gemma still answers "I don't know based on these help articles." Reading is the model's job.

Now look at the card timing line. Every design went to review, and Gemma's answer is right:

```
A card refund typically reaches your account 5-7 business days after Ladle & Loom issues it [refunds.md#Refund timing].
```

"Typically" and "Ladle & Loom" are enough to slip past the rule. That's what review is for. A rule that marked this
wrong would be the bug.

Agent-decides searched once on nearly every question and got all 21. Retrieve-first also got 21, but Gemma searched
again on 20 of them, so it cost about twice the pipeline's calls and over three times its tokens. The line under the
table picks it because it ties agent-decides on matches with two fewer calls. It doesn't weigh the one answer the
pipeline missed against 20 extra calls. That's your call.

So for a support desk I'd start with the pipeline and a good embedder: cheap, and right 20 times in 21. If the misses
matter, let the agent search again, and put a number on what it costs with your model. Agent-decides earns its keep
only when many questions need no search at all.

When a heading is long enough to split into two passages, each passage gets a part number:
`[refunds.md#Refund timing (part 2)]`. The citation then names the exact text, and its version hash belongs to that
passage whichever order search returns them in. A hash tells you the policy changed. It can't show you the old wording.
For that you need a saved copy, which the [desk lab](../../labs/desk/README.md) keeps.
