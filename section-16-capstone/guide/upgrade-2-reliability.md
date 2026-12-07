# Upgrade 2: reliability

One of the [five upgrades](upgrades.md) to [the capstone](../README.md).

Two things go wrong for a customer even when every answer is right. The screen sits blank for eight seconds while the
desk works, and they wonder if it's broken. Or the model's provider has an outage, and every ticket waits for a
timeout before it reaches a person.

This upgrade adds three parts from section 9 to the desk: a stream that shows the customer what the desk is doing, a
circuit breaker that stops calling a provider that keeps failing, and a second model to fall back to.

## Stream the progress, not the words

The usual streaming demo sends the model's words to the screen as they're written. This desk can't do that, and
neither should yours. Every reply goes through the output check first: facts against the record, no raw tool output,
no markup (section 13). A reply streamed word by word has reached the customer before the check has read it.

So the desk streams what it's doing ("Looking up your order", "Checking where your parcel is") as each step happens,
and sends the reply once the check has passed. The customer sees the desk working within a second, and nothing
unchecked ever reaches them. The progress lines come from a fixed list in your code, never from the model or a tool,
so they can't leak an order total or another customer's name.

## What you build

Everything goes in `python/upgrades/reliability.py`, or `csharp/Upgrades/Reliability.cs`.

| Part | What it does |
|---|---|
| `progress(event)` | Turns one of the desk's events into a line for the customer: the route it took, or the tool it's calling. Anything else returns nothing |
| `sse(event, data)` | One server-sent event: `event: NAME`, a line of JSON, then a blank line |
| `sentences(reply)` | Splits the checked reply into sentences, so the screen can show it a sentence at a time |
| `CircuitBreaker` | Closed while calls work. After 3 failures in a row it opens and refuses calls for 30 seconds, then lets one trial call through (half-open). Success closes it; failure opens it again |
| `Fallback(primary, backup, breaker)` | A model that asks the breaker first, calls the primary while it's allowed, and the backup when the primary fails or the breaker is open. With no backup, an open breaker fails at once |

## Build it, one test at a time

```bash
cd section-16-capstone/python
uv run upgrade_tests.py reliability          # C#: dotnet run -- --upgrade-tests reliability
```

Nine tests. The breaker's tests use a fake clock, so they test 30 seconds of cooldown in no time at all. The last test
starts the web service and reads a real stream from `POST /tickets/stream`.

## Turn it on

```bash
DESK_RELIABILITY=on uv run evals.py                                   # the gate, with the breaker around the model
DESK_RELIABILITY=on DESK_MODEL=claude DESK_FALLBACK=local uv run demo.py   # Claude first, Gemma when Claude is down
```

`DESK_FALLBACK` is `local` or `claude`. Leave it out and an open breaker hands the ticket to a person straight away,
which is still better than every ticket waiting on a timeout.

To watch the stream, start the web service and post a ticket:

```bash
DESK_BUILD=reference uv run uvicorn app:app --port 8000
TOKEN=$(curl -s -X POST localhost:8000/login -H 'Content-Type: application/json' -d '{"name":"maya"}' | python3 -c 'import json,sys;print(json.load(sys.stdin)["token"])')
curl -N -X POST localhost:8000/tickets/stream -H "X-User-Token: $TOKEN" -H 'Content-Type: application/json' \
  -d '{"text":"Where is order 2718?"}'
```

## What happens when the provider goes down

To see it without an outage, point Claude at an address that refuses connections. This costs nothing: no call reaches
Anthropic, so the key can be anything.

```bash
ANTHROPIC_API_KEY=not-a-real-key ANTHROPIC_BASE_URL=http://127.0.0.1:9 \
  DESK_RELIABILITY=on DESK_MODEL=claude DESK_FALLBACK=local uv run demo.py
```

On 22 December 2026 the first ticket spent its time on Claude's failed calls before the breaker opened. Every ticket
after that went straight to Gemma, with no time spent on Claude at all.

That run turned up two things worth knowing.

The breaker protects a provider, not a model. The desk uses two Claude models: Haiku for every ticket, and Sonnet for
a second try when the output check holds a reply. The first version wrapped only Haiku, so a held reply still went to
Sonnet, at the same dead address. Both models now share one breaker, because when Anthropic's API is down, it's down
for both.

A fallback model is only as good as its own gate result. Gemma answered every ticket, and the output check held every
reply, because Gemma pasted the tool's raw output into its answer. That isn't the fallback failing: it's the check
doing its job on a weaker model. Run the gate on your backup model before you rely on it (`DESK_MODEL=local uv run
evals.py`).

## One conversation, two models

When the backup takes over in the middle of a ticket, it reads a conversation the first model started. The desk keeps
each turn in its own neutral form (the text and the tool calls) and each model turns that into its own API's format.
Claude's own reply blocks are reused when there are some, and rebuilt from the tool calls when the turn came from
another model. Without that, Claude would see a tool result with no tool call before it, and refuse the request.

## On Azure and AWS

You rarely write the breaker yourself in front of a cloud model. On Azure, the [AI gateway in API
Management](https://learn.microsoft.com/azure/api-management/genai-gateway-capabilities) puts a circuit breaker in
front of each model endpoint, and a priority-based pool uses a lower-priority endpoint only when the breakers on the
higher ones have tripped: the same fallback, configured instead of coded. It isn't in the Consumption tier. On AWS,
[cross-Region inference](https://docs.aws.amazon.com/bedrock/latest/userguide/cross-region-inference.html) lets
Bedrock pick the Region that serves each request, and its own guide still says to "add bounded retries and
multi-Region or multi-model fallback in your application": what this upgrade builds. Either way, the streaming and the
progress lines are still yours: no gateway knows which of your steps is safe to show a customer.

## Try it

- Set the breaker's threshold to 1 and its cooldown to 5 seconds. Run the outage demo again. How many tickets reach
  Claude now?
- Add a progress line for the escalation to the bigger model. Check that the test for "never the data" still passes.
- Make `Fallback` record each fallback in the run's events, so the morning report can count tickets answered by the
  backup model.
