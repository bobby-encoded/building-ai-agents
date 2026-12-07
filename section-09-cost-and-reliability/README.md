# 9 · Cost and reliability

Read with: [Cost and reliability](https://bobbyencoded.com/blog/2026/12/06/building-ai-agents-09-cost-and-reliability)

## Treat the model like any slow service

A model is a remote service that's slow, charges by the token and fails now and then. Treat it like any other: stream
the answer, cache what never changes, use the cheapest model that passes your checks, retry only what's worth
retrying, and decide the budget before you pick the model.

## A busy afternoon

On a busy afternoon at Ladle & Loom, one feature retries an overloaded model in a tight loop, another resends 5,000
tokens of instructions at full price, and nobody can say what the refund route cost last week. This section routes
every call through one place that fixes all of that.

## One gateway for every call

Every model call should go through one place: a **gateway**. It's where you make calls fast
(streaming), cheap (caching, routing), reliable (retries, circuit breakers, rate limits), safe (injection
defence, output checks) and visible (tracing, cost per tenant). This section builds one, in Python and C#, with
nine runnable demos.

The mental model: treat the model like any other **slow, expensive, sometimes failing, partly untrusted
service**. Every pattern here is one you'd use for a payment provider or a search cluster.

The section comes in two parts. Each stands on its own.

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
  minimum are under "Numbers that change" at the end of this README, because they change.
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

## Choose the model from a budget

Write the budget down first: the most a ticket may cost, how slow the 95th percentile may be, and the lowest pass rate
on your evals. `choose_model` (`ChooseModel` in C#) returns the cheapest model that meets all three, or none, and says
which limit each one missed. The run, the table to keep for each feature, and what to do about thinking and effort:
[budgets in, model out](guide/choose-a-model.md).

## One router for every request

The router decides in this order: rules in code, then similarity to example requests, then the default route. After any
answer, a check decides whether to go one step up. On 30 labelled requests it got 20 right offline and 27 with real
embeddings. The misroutes, a trained classifier and an LLM on the same requests, and when embeddings are the wrong tool:
[one router for every request](guide/router.md).

## The rules of the gateway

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

## What can wait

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
