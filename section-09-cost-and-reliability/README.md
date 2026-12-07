# 9 · Cost and reliability

Read with: [Cost and reliability](https://bobbyencoded.com/blog/2026/12/06/building-ai-agents-09-cost-and-reliability)

## The idea

A model is a remote service that's slow, charges by the token and fails now and then. Treat it like any other: stream
the answer, cache what never changes, use the cheapest model that passes your checks, retry only what's worth
retrying, and decide the budget before you pick the model.

## The story

On a busy afternoon at Ladle & Loom, one feature retries an overloaded model in a tight loop, another resends 5,000
tokens of instructions at full price, and nobody can say what the refund route cost last week. This section routes
every call through one place that fixes all of that.

## What this section builds

Every model call in production should go through one place: a **gateway**. It's where you make calls fast
(streaming), cheap (caching, routing), reliable (retries, circuit breakers, rate limits), safe (injection
defence, output checks) and visible (tracing, cost per tenant). This section builds one, in Python and C#, with
nine runnable demos.

The mental model: treat the model like any other **slow, expensive, sometimes failing, partly untrusted
service**. Every pattern here is one you'd use for a payment provider or a search cluster.

The section comes in two parts. Each stands on its own, and each has its own video.

**Part A · Cost and latency** (`part-a`): how fast it feels and what it costs.

| Lesson | Demo | Files |
|---|---|---|
| Streaming: time to first token is what users feel | `stream` | `llm.py`, `sse_server.py` · `Llm.cs`, `SseEndpoint.cs` |
| Prompt caching | `cache` | `llm.py` · `Llm.cs` |
| Routing on checks, fallback, budget caps | `route` | `gateway.py` · `Program.cs` |
| Retries with jitter, circuit breaker, per-tenant rate limit | `resilience` | `resilience.py` · `Resilience.cs` (Polly) |

**Part B · Safe, visible, and the right model** (`part-b`): what goes in, what comes out, and how you see it.

| Lesson | Demo | Files |
|---|---|---|
| Prompt-injection defence | `injection` | `injection.py` · `Injection.cs` |
| OpenTelemetry spans: tokens, cost, latency per call | `otel` | `telemetry.py` · `Telemetry.cs` |
| Structured outputs: validate, check the stop reason, repair once, fail closed | `structured` | `gateway.py` · `Program.cs` |
| Budgets in, model out: the cost and latency table, choosing a model, and effort | `choose` | `budget.py` · `Budget.cs` |
| One router for every request: rules, then similarity, then a check | `semantic` | `semantic_router.py`, `tier_classifier.py` · `SemanticRouter.cs`, `TierClassifier.cs`; `data/` |

## Run it

```bash
# Python
cd section-09-cost-and-reliability/python
uv run gateway.py all            # all nine demos, offline
uv run gateway.py part-a         # part A only: stream, cache, route, resilience
uv run gateway.py part-b         # part B only: injection, otel, structured, choose, semantic
uv run gateway.py resilience     # one demo: stream | cache | route | resilience | injection | otel | structured | choose | semantic
uv run gateway.py semantic --eval     # the router on 30 labelled requests, with a threshold sweep
uv run gateway.py semantic --ladder   # code rules, embeddings, a trained classifier and an LLM, compared
uv run tests.py

# C#
cd section-09-cost-and-reliability/csharp
dotnet run -- all
dotnet run -- part-a
dotnet run -- semantic --ladder
dotnet run -- --test
```

Offline, a deterministic fake model stands in. It is scripted to fail in the ways the demos need (a 529 during
routing, a gullible answer during the injection demo), so you can see every path. With `ANTHROPIC_API_KEY` set
(in `.env` at the repo root, or in your shell), the same code calls Claude. `GATEWAY_MODE=offline` forces the
fake model even with a key. Model names come from `CLAUDE_MODEL`, `CLAUDE_FAST_MODEL` and
`CLAUDE_FALLBACK_MODEL`; an empty value means "use the default".

Python and C# print the same results, not the same text. Timings and retry jitter are real, so they vary.
The C# version uses the libraries you'd use at work (Polly for resilience, `System.Threading.RateLimiting`,
OpenTelemetry's .NET SDK), so their log lines read a little differently: the resilience demo prints the same
attempts and breaker states in both, but Polly draws its own jitter, so the second retry delay differs (0.06 s in
Python, 0.36 s in C#). The tests are the same 17 in both languages, with the same names: one runs every demo
and checks 19 outcomes, and the rest test the rules directly (cache reads cost less, the second call reads the cache,
an empty model setting falls back, an unfinished answer fails closed, a cut-off reply fails clearly, the router
trusts checks rather than confidence, the budget picks the cheapest model that fits, and nine for the router:
rules before similarity, the threshold, the fallback chain, a sensitive request never reaching a hosted model, the
eval's counts, the classifier's weights, leave-one-out, the confidence floor, and rules beating a confident classifier).

## How it works

- Stream. Users judge speed by time to first token, not total time. Server-sent events keep one response
  open; stop the upstream call when the client disconnects, or you pay for tokens nobody reads.
- Cache the stable prefix. Order the prompt stable → volatile (tools, system, examples, then the user turn)
  and mark the end of the stable part. A cache write costs a little more than plain input; a read costs a small
  fraction of it. A prefix under the minimum size silently doesn't cache. The current multipliers and the
  minimum are under "Numbers that change" near the end of this README, because they change.
  A **semantic** cache (reusing answers for similar questions) is a different thing: only safe when the answer
  doesn't depend on who's asking. Any answer cache's key includes the tenant (who is asking) and the corpus version
  (which articles it was built from), or one customer's answer reaches another, or an old policy outlives its article.
- Route cheap first, escalate on checks. Answer on the fast model, then run checks code can verify: the reply
  finished, it matches the schema, it cites a real help article (a section 5 grader fits here too). Escalate when a
  check fails, fall back to another model on overload, and never escalate past a per-request budget: over budget,
  a person answers. The demo also asks for a confidence score and logs it without using it. The model's own
  confidence is a weak signal; if you use it, calibrate it against your golden set first. The offline demo shows why:
  its scripted fast model is 0.95 sure that a washed linen throw can come back, cites nothing, and is wrong. The
  system prompt carries the three help articles, so a real model has something to cite. In a live run, 2026-12-06,
  `claude-haiku-5-5` answered all three questions from them, cited a real article each time, and nothing escalated.
- Retry only what's transient. 429, 529, 5xx and timeouts retry with exponential backoff, full jitter, and
  `retry-after` respected. A 400 is a bug: fail fast. A circuit breaker stops hammering a sick dependency. When
  the gateway retries, turn the SDK's own retries off, or attempts multiply.
- Treat documents as data. Screen untrusted text, wrap it clearly as data, check the output (a canary token,
  unknown links), and keep the agent's permissions small, because no screen catches everything.
- One span per call. OpenTelemetry GenAI attributes (model, tokens, finish reason) plus your own (tenant,
  route, cost). Redact personal data before it reaches a log. This is one model call. An agent run is a tree of
  these: one span for the run, one for each model call and one for each tool call. The GenAI conventions now live in their own repo,
  [semantic-conventions-genai](https://github.com/open-telemetry/semantic-conventions-genai), and are still marked
  "Development", so names change: `gen_ai.usage.cache_creation.input_tokens` became
  `gen_ai.usage.cache_write.input_tokens`. Keep them in one file (`telemetry.py`, `Telemetry.cs`).
- Validate structured output. Ask for JSON that matches a schema, check it and the business rules, repair
  once, then fail closed.
- Check the stop reason. Only `end_turn` means the model finished on its own. `max_tokens` means it was cut
  off, `refusal` means it declined, `pause_turn` means a server tool paused it. Treat anything else, including
  a value your code has never seen, as unfinished, even if the text happens to parse. In C#, read the SDK's
  typed value with `message.StopReason?.Raw()`, which gives the exact wire string. Every call in this section goes
  through `reply_text` (`Replies.ReplyText`), which returns the text only on `end_turn` and otherwise raises a
  clear "cut off at max_tokens" error. Short calls get 2,000 tokens and `effort: "low"`, because Sonnet 5.5 and
  Haiku 5.5 think by default and a 60-token limit comes back empty. A stream ends with its stop reason in the
  `done` event, for the same reason.

## Budgets in, model out

Write the budget down before you pick a model: the most a ticket may cost, how slow the 95th percentile may be,
and the lowest pass rate on your evals you'll accept. Those are design inputs, like "every refund is approved by a
person". `choose_model` (`ChooseModel` in C#) takes a budget and a table of models and returns the cheapest model
that meets all three, or none, with the limit each one misses:

```
$ uv run gateway.py choose
  model     quality  cost/ticket    p95
  frontier    0.98   $0.0310     9.5 s
  smart       0.96   $0.0118     6.2 s
  fast        0.88   $0.0036     2.1 s
  local       0.74   $0.0000    14.0 s

  support replies   ≤ $0.0200, p95 ≤ 8.0 s, quality ≥ 0.90
    → smart; cheaper ones miss: fast (quality), local (quality+latency)
  live chat         ≤ $0.0200, p95 ≤ 3.0 s, quality ≥ 0.90
    → none fits: frontier (cost+latency), smart (latency), fast (quality), local (quality+latency).
    Change the design (stream, so time to first token is what users wait for) or the budget.
  overnight triage  ≤ $0.0050, p95 ≤ 60.0 s, quality ≥ 0.85
    → fast; cheaper ones miss: local (quality)
```

The numbers in that table are an example, not prices. The point is the shape: when nothing fits, the budget tells
you to change the design (stream, cache, split the job, route) instead of quietly accepting a slower or worse
answer. The same budget comes back in the capstone's brief and release gate.

### The cost and latency table

Keep one table per feature, measured from your own traces, and update it when a model or a prompt changes:

| Route | Model | Median input / output tokens | Cache hit rate | p50 / p95 latency | Cost per 1,000 requests |
|---|---|---|---|---|---|
| general questions | fast | | | | |
| refunds | smart | | | | |
| … | | | | | |

Choosing a model: start with the most capable model at low effort and measure quality; then try the
smaller model on the routes where quality holds.

Thinking and effort. Current Claude models think adaptively: the model decides how much to think, and you
steer it with the `effort` setting (lower effort, fewer tokens, faster answers). The older fixed
`budget_tokens` setting now returns a 400 error on 4.7+ and 5.x models, so code copied from older examples
breaks. Effort is one more column in the table: measure quality and cost at two effort levels before you pick
one. See [extended thinking](https://platform.claude.com/docs/en/build-with-claude/thinking). Weigh quality, cost, latency, and data rules (where the data may
be processed). Open-weight or local models make sense when data can't leave your network, or at very high volume
on a narrow task; measure them on the same evals (section 5).

RAG or fine-tuning? Prompt and retrieve first: a better prompt and the right articles fix most answers, and
you can change them in a minute. Fine-tune only a small model doing one narrow, high-volume job (say, tagging every
ticket), and only after your golden set shows the prompt can't get there. Structured outputs now do what fine-tuning
was once used for, getting the format right. And raising effort now does what self-consistency voting (ask five
times, keep the majority) used to do, in one call.

Prices and limits change: check the provider's pricing page before you quote a number.

## One router for every request

By now this section has made five routing decisions: cache only general answers, cheap first and escalate on a
failed check, screen for injection, keep personal data out of logs, pick a model from the budget
(the budget). `semantic_router.py` (`SemanticRouter.cs`) puts them in one order, cheapest and safest first:

1. **Code rules.** A card number, email or phone (the `redact` patterns) sends the request down the `sensitive`
   route: the local model only. Escalating it to a hosted model is refused in code (`allowed`, `next_step`), and a
   test checks that no labelled sensitive request can reach one. If the local answer fails its check, a person
   answers. A hit on the injection patterns sends it to `guard`: no model call, a person reads it.
2. **Embedding similarity, by topic.** `data/routes.json` holds example requests for each route. The request is
   embedded and compared with every example (cosine on section 3's vectors), and the best route wins if its score
   clears the threshold. `simple` (FAQ-shaped) goes to the local model and may use the general-answer cache; `hard`
   goes to the model the `choose_model` picks for the support budget.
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

### Measuring misroutes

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

### The ladder: four ways to decide, cheapest first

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

### Where embeddings beat an LLM classifier, and where they don't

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

Credits: routing as a pattern, Anthropic's
["Building effective agents"](https://www.anthropic.com/research/building-effective-agents) (19 Dec 2024).
Classifying by the most similar example: OpenAI's [embeddings guide](https://developers.openai.com/api/docs/guides/embeddings).
When an LLM classifier is the better choice: Anthropic's
[ticket-routing guide](https://platform.claude.com/docs/en/about-claude/use-case-guides/ticket-routing).

### A hosted decision classifier

You can also buy step 4. [LiteLLM's auto router](https://docs.litellm.ai/docs/auto_router/decision_classifiers) can
use a decision model as its classifier, including Jev, TypeSafe's hosted API (`provider: jev`, model `jev-latest`),
which returns a choice with a confidence score. Two things to keep in mind. LiteLLM's
[benchmark](https://docs.litellm.ai/blog/jev-auto-router-benchmark) (20 September 2026) measures agreement with labels
the authors wrote themselves, not answer quality: Jev matched 95% of 80 synthetic cases against 73.75% for Haiku, and
the post itself says it "does not establish general classification accuracy or the quality of the final answers".
And a hosted classifier sees the prompt (LiteLLM's docs also note Jev calls "can incur TypeSafe charges"). That's why
the code rules run first: a ticket with a card number never reaches it, and our order already does that. The unsure
case stays yours, too. LiteLLM's `classifier_fallback` sends a classifier that fails (an error or a timeout) to a
default model, but the page sets no confidence cutoff, and it warns that "confidence scores from different model
families are not interchangeable accuracy estimates". So a floor like ours, where an unsure answer goes to the bigger
model, is a number you pick and test on your own labelled requests. If you'd rather host it yourself, the same LiteLLM page lists self-hosted
classifiers, and any OpenAI-compatible server, Ollama included, can be the classifier with `classifier_type: llm`.
That's step 4 of the ladder.

## What we decided

| Decision | Why |
|---|---|
| Decide the budget before picking the model | The budget is a design input. Over budget, a person answers |
| Stream the answer, and stop the upstream call when the client disconnects | People judge speed by the first words, and you pay for tokens nobody reads |
| Order the prompt from stable to volatile and cache the stable prefix | A cache read costs a small fraction of plain input |
| An answer cache's key includes who is asking and which version of the articles it came from | Otherwise one customer's answer reaches another, or an old policy outlives its article |
| Answer on the fast model first, and escalate only when a check in code fails | The cheapest model that passes your checks is the right one |
| The model's own confidence is logged and not used | It is a weak signal: the scripted fast model is 0.95 sure and wrong |
| Retry only 429, 529, 5xx and timeouts, with backoff and jitter. A 400 fails fast | A 400 is a bug, and retrying it only repeats the bug |
| Structured output is validated, repaired once, then fails closed | Text that happens to parse is not the same as a correct answer |
| Only `end_turn` counts as finished | A reply cut off at `max_tokens` can look complete |

## When not to

Don't build all seven layers on day one for a single prototype. Streaming and a cost log are worth having from
the start; the circuit breaker can wait until you have traffic that would trip it, and the per-tenant limiter
until you have tenants. A semantic cache is the one to skip unless every answer is the same for everyone.
If you buy a hosted gateway instead, use this list as the questions to ask it.
Don't train a classifier before you have labelled requests to score it on: until then, the code rules and the
escalate-on-check are enough.

## Try it

1. Run `uv run gateway.py cache`. Then, in `demo_cache`, make the system prompt differ on call 3 (add the call
   number to it) and run it again. Watch `cache_read` drop to 0 and the cost jump. A timestamp in a system prompt
   does the same thing.
2. In the offline model (`_answer` in `llm.py`, `Answer` in `Llm.cs`), make the repaired triage answer still say
   `"priority": "critical"`. The demo should fail closed and send the ticket to the human queue.
3. Put `CLAUDE_MODEL=` (empty) in `.env` and run `route`: it still escalates to the default model. Now change
   `env_or` back to `os.environ.get(name, default)` and run `uv run tests.py` to see which test catches it.
4. In `budget.py` (or `Budget.cs`), give the live-chat budget a p95 of 6.5 seconds and run `choose`. Which model
   wins now? Then raise the minimum quality to 0.97 and read which limit each model misses.
5. Add "How many days do I have to send something back?" to the `simple` examples in `data/routes.json` and run
   `uv run gateway.py semantic --eval`. Which misroutes go away, and does anything new break? Then write three
   requests of your own into `data/route_labels.jsonl` (one in another language) and run `--ladder`.

## On Azure and AWS

You built this by hand so you know what it does. In a cloud account, these do the same job
(checked 2026-12-06; names change, so check the link):

| Built here | Azure | AWS |
|---|---|---|
| Token limits, caching, fallback with a circuit breaker | the [AI gateway in API Management](https://learn.microsoft.com/en-us/azure/api-management/genai-gateway-capabilities): token limit, semantic cache and circuit breaker policies | [cross-Region inference](https://docs.aws.amazon.com/bedrock/latest/userguide/cross-region-inference.html) for capacity, [prompt caching](https://docs.aws.amazon.com/bedrock/latest/userguide/prompt-caching.html) |
| Injection screen | [Prompt Shields](https://learn.microsoft.com/en-us/azure/ai-services/content-safety/concepts/jailbreak-detection) in Azure AI Content Safety | the prompt-attack filter in [Bedrock Guardrails](https://docs.aws.amazon.com/bedrock/latest/userguide/guardrails.html) |
| Spans per call | Application Insights, through [Foundry tracing](https://learn.microsoft.com/en-us/azure/foundry/observability/concepts/trace-agent-concept) (OpenTelemetry) | [CloudWatch generative AI observability](https://docs.aws.amazon.com/AmazonCloudWatch/latest/monitoring/GenAI-observability.html) (OpenTelemetry through the AWS Distro) |
| One router: by topic, by data, by difficulty | [model router in Microsoft Foundry](https://learn.microsoft.com/en-us/azure/foundry/openai/concepts/model-router) picks a model per request (version 2025-11-18 GA; Auto and per-request controls are preview) | [Bedrock intelligent prompt routing](https://docs.aws.amazon.com/bedrock/latest/userguide/prompt-routing.html): two models from one family; default routers are Nova and Llama, English prompts only |
| Structured outputs | check the model's page in Foundry | [structured outputs for Claude](https://docs.aws.amazon.com/bedrock/latest/userguide/claude-messages-structured-outputs.html) |

What stays yours on any cloud: routing on checks, the budget choice, repairing once then failing closed
(structured output), and the rule that a ticket with a card number never leaves your machine. A managed router picks a model
for quality and cost; it doesn't know your data rules.

## Numbers that change

Kept here rather than said on camera, because they change (checked Nov 2026,
[prompt caching docs](https://platform.claude.com/docs/en/build-with-claude/prompt-caching)):
- Cache writes cost 1.25× input with the 5-minute TTL, 2× with the 1-hour TTL.
- Cache reads cost 0.05× input (a twentieth) on Sonnet 5.5 and Opus 5.5, and 0.1× on Haiku 5.5.
- The minimum cacheable prefix is 512 tokens on the current models.
- In the offline demo, calls two and three cost about a twelfth of an uncached call, not a twentieth: only the
  cached part gets the discount, and the output tokens still cost full price.

Next: [section 10, context and memory](../section-10-context-and-memory/README.md).
