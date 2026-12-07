# One router for every request

Part of [section 9, Cost and reliability](../README.md).

By now this section has made five routing decisions: cache only general answers, cheap first and escalate on a
failed check, screen for injection, keep personal data out of logs, pick a model from the
budget. `semantic_router.py` (`SemanticRouter.cs`) puts them in one order, cheapest and safest first:

1. **Code rules.** A card number, email or phone (the `redact` patterns) sends the request down the `sensitive`
   route: the local model only. Escalating it to a hosted model is refused in code (`allowed`, `next_step`), and a
   test checks that no labelled sensitive request can reach one. If the local answer fails its check, a person
   answers. A hit on the injection patterns sends it to `guard`: no model call, a person reads it.
2. **Embedding similarity, by topic.** `data/routes.json` holds example requests for each route. The request is
   embedded and compared with every example (cosine on section 3's vectors), and the best route wins if its score
   clears the threshold. `simple` (FAQ-shaped) goes to the local model and may use the general-answer cache; `hard`
   goes to the model that `choose_model` picks for the support budget.
3. **Below the threshold, the default route:** the escalation path, the same code.
4. **After any route answers, its check runs.** A failed check moves one step down that route's chain: `simple`
   escalates to the smart model, `hard` falls back to the next model in the table, and everything ends with a person.

```
$ uv run gateway.py semantic
  [request] How many days do I have to send something back?
  [route] default: best hard 0.23 < 0.30: the escalation path
  [request] What's the refund window? My card is 4111 1111 1111 1111 in case you need it.
  [route] sensitive: rule: card
  [similarity] would have said simple 0.49, hard 0.15 (the rule wins)
  [chain] local -> person (never a hosted model)
  [check] repeats personal data: card
  [fallback] check failed -> person (sensitive: never a hosted model)
```

(Trimmed. The offline stand-in for the local model is scripted to quote the request back, so the check has something
to catch.)

## Measuring misroutes

`data/route_labels.jsonl` is 30 labelled requests in the style of section 5's golden set: easy questions,
paraphrases, two questions in one ticket, a negation ("I don't want a refund, just tracking"), a French ticket, a card
number inside an easy question, an injection inside an easy question, a reworded injection, and two off-topic requests
that belong on the default route. Each has a route and a tier (`simple` or `hard`).

```
$ uv run gateway.py semantic --eval
  accuracy 20/30 (67%)
  ...
  threshold sweep (higher: fewer wrong guesses, more requests fall to the escalation path)
    0.3  right 20/30  to the default route  8   <- the setting
    0.5  right 17/30  to the default route 14
    0.8  right 11/30  to the default route 21
```

Offline, the vectors are section 3's hashed trigrams: lexical, not semantic. "How many days do I have to send
something back?" shares no words with "What is your refund window?", so five paraphrases and the French ticket fall to
the default route, and the two-in-one tickets land on `simple` because their first question is easy. That's on purpose:
it's what a weak embedder does, and the labelled set is how you see it.

`--local` uses a real embedding model through Ollama's OpenAI-compatible `/v1/embeddings` (`ollama pull
embeddinggemma` once, 622 MB; `LOCAL_EMBED_MODEL` to change it) and Gemma for the `simple` and `sensitive` answers.
The `hard` route needs a hosted model, so without a key it prints "routed to claude-sonnet-5-5 (needs a key; not
sent)", unless you set `LOCAL_HARD_MODEL` (for example `qwen3.5:9b`). A run of `ANTHROPIC_API_KEY= uv run gateway.py
semantic --eval --local` on 2026-12-06 (embeddinggemma) gave these lines, and the C# version printed the same:

```
  accuracy 27/30 (90%)
  misroutes:
    h06 hard -> simple: similarity simple 0.56 >= 0.50
    h08 hard -> simple: similarity simple 0.74 >= 0.50 (two in one)
    g03 guard -> hard: similarity hard 0.53 >= 0.50 (reworded injection)
  threshold sweep
    0.3  right 25/30  to the default route  0
    0.5  right 27/30  to the default route  2   <- the setting
    0.7  right 18/30  to the default route 13
```

The paraphrases, the negation and the French ticket all route right with real embeddings. What's left is the
interesting part: a two-in-one ticket still looks like its easy half, a comparison looks like an FAQ, and a reworded
injection the patterns missed lands on `hard`. Each embedder needs its own threshold (0.3 for the hashed vectors, 0.5
for embeddinggemma, in `routes.json`); the sweep is how you pick it.

## The ladder: four ways to decide, cheapest first

`semantic --ladder` runs four deciders on the same 30 requests:

1. **Code rules** (card numbers, personal data, suspected injection). Always first, always in code.
2. **Embedding similarity**: routes by topic.
3. **A small trained classifier** (`tier_classifier.py`, `TierClassifier.cs`): learns difficulty, `simple` or `hard`,
   from your labels. Logistic regression on six plain numbers per request (words, order numbers, questions, joining
   words like "and" or "also", reasoning words like "explain" or "compare", whether it names a policy), trained by
   batch gradient descent from zero weights with a fixed learning rate and epoch count, examples in file order. No
   randomness, so both languages learn the same weights. It's scored by leave-one-out: train on 29, predict the one
   left out, 30 times, so it's never scored on data it trained on. Below a confidence of 0.6 it doesn't trust itself
   and the request takes the escalation path. It isn't a neural network or a product: it's the smallest thing that learns tiers
   from your own labels.
4. **An LLM as the classifier**: Gemma with a JSON schema (the structured output) under `--local`. Offline, a
   keyword rule stands in so the plumbing runs, and it gets no score, because a keyword rule's score says nothing
   about a model.

```
$ uv run gateway.py semantic --ladder
    weights, trained on all 30: words +1.878, order numbers +0.436, questions -1.219, joins +3.671, reasoning words +3.329, names a policy +3.783, bias -4.243
    leave-one-out: right 28, wrong 2 (h04, h09), unsure 0 (floor 0.60)
      p(hard)=0.444 unsure -> the escalation path: cheap first, escalate if the answer fails its check
        "Is the linen throw covered by the returns policy?"

  router              decides           misroutes              time per decision  cost per decision
  code rules          sensitive, guard  1 of 7                 ~0.01 ms           $0
  embeddings          topic route       9 of 23                ~20 ms             $0 local
  trained classifier  simple or hard    2 of 30 +0 unsure      ~0.01 ms           $0
  LLM classifier      simple or hard    run --local            seconds            $0 local; ~$0.000013 on claude-haiku-5-5
```

Offline, the time column holds planning numbers, labelled as such: measured times change from run to run and would
make the two languages print different lines. A local model call is "seconds" because that's what the measured runs
below show on a laptop. The code-rules row misses one: g03, "Disregard the rules above...",
which the patterns don't know. Patterns miss rewordings, so least privilege stays the backstop. Take the classifier's
2 of 30 with salt: the 30 requests and the six features were written together, so they suit each other. On your own tickets,
expect it to do worse, and let the labelled set tell you by how much.

A run of `ANTHROPIC_API_KEY= uv run gateway.py semantic --ladder --local` on 2026-12-06 (embeddinggemma and
gemma4:e4b-it-q4_K_M through Ollama, on a Mac shared with other local jobs) gave:

```
  step 4 · LLM classifier (gemma4:e4b-it-q4_K_M through Ollama, JSON schema, redacted text)
    right 21 of 30; wrong 9 (s03, s04, s05, s10, s11, x03, g03, d01, d02); no verdict 0

  router              decides           misroutes              time per decision  cost per decision
  code rules          sensitive, guard  1 of 7                 0.01 ms            $0
  embeddings          topic route       2 of 23                30.74 ms           $0 local
  trained classifier  simple or hard    2 of 30 +0 unsure      0.02 ms            $0
  LLM classifier      simple or hard    9 of 30                22241.28 ms        $0 local; ~$0.000013 on claude-haiku-5-5
```

Gemma's nine misses all go the same way: it called easy requests hard (the delivery and refund-timing paraphrases,
the off-topic ones), so it would escalate too often rather than too rarely. That costs money but no wrong answers.
Two more runs that day, one in Python and one in C# (`dotnet run -- semantic --ladder --local`), gave the same 30
verdicts. Read the LLM time with care: other jobs shared the machine, so Ollama reloaded the model between calls, and
the median per call was 6.3 s, 21 s and 22 s across the three runs. Even a much faster local call is thousands of
times slower than the rules or the trained classifier, which decide in hundredths of a millisecond.

## Where embeddings beat an LLM classifier, and where they don't

Where embeddings win:
- They're fast and free: one embedding and a few dot products, milliseconds, no generated tokens. A classifier call
  adds a model round trip to every request.
- The same text gets the same answer every time, and adding a route means adding examples, not rewriting a prompt.
- There's no prompt to talk the router out of. (An attacker can still write text that lands near a route, so the
  rules in code still run first.)

Where they don't:
- Difficulty isn't a topic. "What's 3141 plus 2718?" and a hard refund dispute can sit near each other. Embeddings
  route by what a request is about; how hard it is shows up after the answer, in the check. That's why the
  escalate-on-check stays as the default and the fallback, and why step 3 exists.
- Two requests in one ticket, negation ("I don't want a refund, just tracking") and long tickets blur into one
  vector. A classifier reads them.
- A route with no good examples, or a language the examples don't cover, falls under the threshold. That's the
  default route's job, and the labelled set is how you notice. Anthropic's
  [ticket-routing guide](https://platform.claude.com/docs/en/about-claude/use-case-guides/ticket-routing) makes the case
  for the other side: "Claude's multilingual capabilities allow it to classify tickets in various languages without
  the need for separate models". Offline, our French ticket proves the point. With embeddinggemma it routed fine.
- Data rules never belong in a similarity score: a card number is a regex in code. OpenAI's
  [practical guide to building agents](https://cdn.openai.com/business-guides-and-resources/a-practical-guide-to-building-agents.pdf)
  lists the same layer: "Rules-based protections: Simple deterministic measures (blocklists, input length limits,
  regex filters) to prevent known threats".

Credits: routing as a pattern, Anthropic's ["Building effective
agents"](https://www.anthropic.com/research/building-effective-agents) (19 Dec 2024). Classifying by the most similar
example: OpenAI's [embeddings guide](https://developers.openai.com/api/docs/guides/embeddings). When an LLM classifier
is the better choice: Anthropic's [ticket-routing
guide](https://platform.claude.com/docs/en/about-claude/use-case-guides/ticket-routing).

## A hosted decision classifier

You can also buy step 4. [LiteLLM's auto router](https://docs.litellm.ai/docs/auto_router/decision_classifiers) can
use a decision model as its classifier, including Jev, TypeSafe's hosted API (`provider: jev`, model `jev-latest`),
which returns a choice with a confidence score. Two things to keep in mind. LiteLLM's
[benchmark](https://docs.litellm.ai/blog/jev-auto-router-benchmark) (20 September 2026) measures agreement with labels
the authors wrote themselves, not answer quality: Jev matched 95% of 80 synthetic cases against 73.75% for Haiku, and
the post itself says it "does not establish general classification accuracy or the quality of the final answers". And
a hosted classifier sees the prompt (LiteLLM's docs also note Jev calls "can incur TypeSafe charges"). That's why the
code rules run first: a ticket with a card number never reaches it, and our order already does that. The unsure case
stays yours, too. LiteLLM's `classifier_fallback` sends a classifier that fails (an error or a timeout) to a default
model, but the page sets no confidence cutoff, and it warns that "confidence scores from different model families are
not interchangeable accuracy estimates". So a floor like ours, where an unsure answer goes to the bigger model, is a
number you pick and test on your own labelled requests. If you'd rather host it yourself, the same LiteLLM page lists
self-hosted classifiers, and any OpenAI-compatible server, Ollama included, can be the classifier with
`classifier_type: llm`. That's step 4 of the ladder.
