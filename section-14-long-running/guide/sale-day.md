# Sale day: 400 tickets at once

Part of [section 14, Long-running work](../README.md).

The backlog was one long job. A sale is the opposite: hundreds of short jobs in the same hour, all asking the same provider
for the same model. Each ticket on its own works. Together they run into the provider's rate limits, and the way the
code reacts to a 429 decides whether the shop answers its customers or makes things worse.

`saleday.py` (`SaleDay.cs`) is a simulation, not a model run. Time is a counter in milliseconds, the random numbers
come from one seed, and the "provider" is a small class that follows the rules the providers publish:

- Limits on requests, input tokens and output tokens per minute (RPM, ITPM, OTPM), per model class. Any one of them
  trips a 429.
- The limits refill continuously, like a token bucket, so a minute's allowance can't be spent in one burst. Anthropic's
  [rate limits page](https://platform.claude.com/docs/en/api/rate-limits): "a rate of 60 requests per minute (RPM)
  might be enforced as 1 request per second."
- A rejected request still counts against the request limit. That's OpenAI's rule ("unsuccessful requests contribute
  to your per-minute limit", [rate limits guide](https://developers.openai.com/api/docs/guides/rate-limits)); the
  simulation uses it for both models.
- A 529 is `overloaded_error`: "high traffic across all users"
  ([Claude API errors](https://platform.claude.com/docs/en/api/errors)). Your own limiter can't prevent it.

The limits are tiny (80 requests a minute) so that 400 tickets are enough to hit them, and the prices are examples in
the style of section 9's table. Because nothing is real, the numbers are the same on every run and in both languages.

The day: 340 customers, four in ten of them in the first ten minutes, and Leo, who sends 60 tickets in one minute
(a browser extension that resubmits the form). Every ticket goes through section 11's supervisor: a plan call, one
specialist (two for a refund), and a reply. A deploy restarts the workers at 19:00. From 30:00 to 31:30 the provider
is overloaded for everyone and half the smart calls get a 529.

```
$ uv run run.py saleday
                                   429s retries failed in 1 h      p95 p95 others $/ticket refund x2
  before: no queue, naive retries  1476    1212    136    263 no reply   no reply  $0.0363         1
  + queue, 2 tickets at a time     1633    1336    154    245 no reply   no reply  $0.0336         1
  + jitter, retry budget            221      78     76    323 no reply   no reply  $0.0349         1
  + token buckets at the limits       0      10      1    398   184.5s     185.3s  $0.0336         1
  + fair turns per customer           0      10      1    398   559.2s      63.3s  $0.0336         1
  + cheap route, simple tickets       0       8      1    399     7.0s       7.1s  $0.0175         1
  + durable state                     0       8      1    399     7.0s       7.1s  $0.0175         0

  most tickets in flight at once: before 15, with the queue 2
  model calls per answered ticket: before 3.7, after 2.3
  before: section 9's budget: $0.0363 a ticket ✗ (≤ $0.0200), p95 no reply ✗ (≤ 8.0s)
  after:  section 9's budget: $0.0175 a ticket ✓ (≤ $0.0200), p95 7.0s ✓ (≤ 8.0s)
```

"In 1 h" is throughput: tickets answered by 60:00. The p95 counts a ticket with no reply as the slowest of all, so
"no reply" means more than one customer in twenty never heard back. The budget is section 9's for support replies.

Before. Every ticket starts the moment it arrives, and every 429 is retried after exactly one second, five times,
ignoring `retry-after`. Rejected requests still use up the request limit, so the retries cause more 429s: 1,476 of
them, and 136 tickets fail. When a specialist fails, the supervisor plans again and tries once more, which is section 11's
"retry once" and costs a call each time: 3.7 calls per answered ticket where the plan needs 3.4, and $0.0363 a
ticket against a budget of $0.0200.

A queue, two tickets at a time. Tickets wait in a queue and two workers take them, so the provider never sees more
than two at once (it saw 15 before), and the queue absorbs the burst instead of the provider. On its own it doesn't
cut the 429s: two workers retrying on the same second, against a limit that refills one call a second, keep losing
to each other. A concurrency limit caps how much is in flight; it isn't a rate limit.

Jitter and a retry budget. Section 9's retry rule: back off exponentially with full jitter (a random wait between zero
and 0.5, then 1 second; Anthropic's SDK backs off from 0.5 to 8 seconds), wait at least as long as `retry-after` says,
and stop at three attempts. On top of that, a retry budget: every first try earns a tenth of a retry, so retries can
never be more than about 10% of the traffic. 429s fall from 1,633 to 221 and retries from 1,336 to 78. Nothing is
imported from section 9 here: its retry code sleeps in real time and section 9 brings the Anthropic SDK and Polly.
The rule is the same; open `resilience.py` in section 9 next to `on_error` and compare.

Token buckets at the limits. Our side keeps its own three buckets per model, set to the provider's RPM, ITPM and
OTPM, and a worker waits for room before it sends. The provider never has to say no: zero 429s, and the only failure
left is a refund ticket that arrived in the middle of the 529 window and ran out of tries. It goes to a person. The
p95 is now honest about the real problem: there isn't enough capacity at the start of the sale, so people wait in
the queue (185 seconds at p95).

Fair turns per customer. Leo's 60 tickets arrive in one minute and, first come first served, everyone after him
waits behind all 60. Taking tickets in turn per customer (one of Leo's, one of each other customer waiting, then Leo
again) cuts everyone else's p95 from 185 to 63 seconds. Leo's own tickets wait longer, and the overall p95 goes up
to 559 seconds because it's now mostly Leo. A daily cap per customer (section 13) exists for the same reason: one
chatty client shouldn't spend everyone's capacity.

The cheap route. Section 9's router sends simple tickets ("where is order 2718?") to one call on the fast model
instead of the supervisor's three. The fast model has its own limits (they're per model class), so the smart model's
limit is left for refunds. Cost per ticket halves, to $0.0175, and the p95 drops to 7.0 seconds: inside section 9's
budget on both. The router itself isn't imported (section 9's router embeds requests with section 3's vectors); the
simulation knows which tickets are simple.

Durable state. At 19:00 a deploy restarts the workers. Without durable state, a ticket in flight starts again from its
first call, and one of them had already asked for a refund: it asked again. With section 8's checkpoints the workers
keep nothing in memory, so any worker can pick up any ticket and carry on after the last finished call. Refunds
requested twice: 1 to 0. The same idea as `notes.md`, for many workers instead of one.

## Three more cases from the providers' docs

```
== a ramp limit: the same day, after a quiet night (10 requests a minute)
  send at the full limit from 0:00           ramp 429s   9   retries  17   p95  118.0s
  start at the quiet rate, +1 step a minute  ramp 429s   0   retries   8   p95  118.5s

== prompt caching: every ticket through the supervisor, so the input-token limit binds
   (calls/min: smart calls the provider took, busiest ten minutes)
                                                  calls/min      p95 $/ticket
  no prompt cache                                      60.8   559.2s  $0.0335
  80% cache hits, our bucket counts every token        60.8   559.2s  $0.0224
  80% cache hits, our bucket counts as Anthropic       73.1   272.1s  $0.0224
  80% cache hits, cached tokens count (OpenAI)         60.8   559.2s  $0.0224

== a spend cap: the organisation's limit for the day ($3.0000) is reached; the 429 has no retry-after
  retry it like any 429                retries after the cap  39   failed 196   waiting for a person   0
  never retry it: stop, call a person  retries after the cap   0   failed   0   waiting for a person 196
```

Ramp limits. Anthropic: "After a sharp increase in usage, requests can return a 429 error even while you're under
your ITPM and OTPM rate limits", with `error_code: ramp_limit_exceeded`. The advice is to "increase it by at most one
step per minute" and to "Start scheduled or bulk jobs at a low rate and spread requests evenly". Sending at full speed
from the first second gets 9 ramp 429s; stepping up from last night's rate gets none, for about the same p95. The docs don't
publish the step size, so the simulation's own step matches the simulated provider's: read the p95 as a best case.
Work that can wait doesn't need any of this: "The Message Batches API isn't subject to ramp limits."

Cached reads and the input limit. On Anthropic, "The API's default ITPM rate limits count only uncached input
tokens." The docs' example: "With a 2,000,000 ITPM limit and an 80 percent cache hit rate, you could effectively
process 10,000,000 total input tokens per minute". Here each smart call has a 1,600-token prefix (system prompt and
policies) that 80% of calls read from the cache. The cost drops in every cached row, but throughput only rises when
our own bucket counts tokens the way the provider does: 60.8 to 73.1 calls a minute, and the p95 halves. A bucket that
still counts every token throttles you for nothing. On OpenAI, cached tokens count: "Cached input tokens still count
toward tokens-per-minute limits. Prompt caching does not change how rate limits are calculated"
([prompt caching](https://developers.openai.com/api/docs/guides/prompt-caching)). The cache saves money there, not
throughput.

A spend cap. When the organisation's spend limit is reached, Anthropic returns the same `rate_limit_error` type
with `error_code: enforced_spend_limit_reached`, and "the response has no `retry-after` header. Retrying, including
the SDK's automatic retries, fails until access resumes." A retry rule that treats every 429 alike sends 39 retries
into a wall and fails 196 tickets. Checking the error code and stopping at the first one fails none: the queue pauses,
196 tickets wait (durably) for a person to raise the cap, and nothing is spent on retries. OpenAI says the same: "Don't
retry quota, billing, or other errors that require you to take action."

You can't buy your way out of the limit with Anthropic's Priority Tier: the [service tiers
page](https://platform.claude.com/docs/en/api/service-tiers) says "Service tiers are legacy" and capacity commitments
"are no longer available for purchase". The levers are the ones above, plus asking for a higher limit before the sale.

## Compound reliability

```
== compound reliability: every step works 95% of the time
   1 step   0.95  ███████████████████  one retry a step: 0.998
   2 steps  0.90  ██████████████████   one retry a step: 0.995
   ...
   5 steps  0.77  ███████████████      one retry a step: 0.988
   ...
  10 steps  0.60  ████████████         one retry a step: 0.975
```

A step that works 95% of the time sounds fine. Ten of them in a row work 0.95^10, about 60% of the time. That's why
the supervisor's extra calls cost more than money: every call is one more step that can fail. Anthropic measured the
token side in [How we built our multi-agent research
system](https://www.anthropic.com/research/multi-agent-research-system) (13 June 2025): "In our data, agents typically
use about 4× more tokens than chat interactions, and multi-agent systems use about 15× more tokens than chats." Section 11
measured the same shape on this shop: the supervisor made 28 calls to the generalist's 19 offline, and 45 to 21 on
Gemma. One retry per step pulls ten steps back to 0.975, but only if the failures are independent. A provider outage
fails every retry at once, which is why the 529 window still cost a ticket.

## On a real model (`saleday --local`)

The simulation can't tell you what your own machine does with more than one request at a time, so `--local` sends 20
short tickets (one call each, at most 60 tokens back) to Gemma through Ollama at concurrency 1, 2 and 4, and times
them. All 20 arrive at once; the p95 includes the wait.

One run of gemma4:e4b-it-q4_K_M on 2026-12-06 (`uv run run.py saleday --local`), trimmed:

```
--local · 20 tickets at once on gemma4:e4b-it-q4_K_M (local, real timings; yours will differ)
  concurrency 1  T01  replied at 0.8s
  concurrency 1  T02  replied at 1.5s
  ...
== concurrency 1: 20 tickets in 16.0s, 74.9 a minute, p95 15.2s
== concurrency 2: 20 tickets in 17.7s, 68.0 a minute, p95 16.8s
== concurrency 4: 20 tickets in 17.5s, 68.8 a minute, p95 16.5s
```

Concurrency bought nothing. Two or four at a time took slightly longer than one, and every ticket waited longer.
On the Mac that ran it, Ollama is effectively doing one request at a time, so extra concurrency only moves the waiting from
your queue into the server's. The C# version, run the same afternoon, said the same (70.0, 62.8 and 63.8 tickets a
minute).

Another run the same day, while other jobs were using the same Ollama, looked very different: 11.5, 21.8 and 30.6
tickets a minute. Concurrency seemed to help, but only because more requests in flight got this program a bigger
share of a busy server, at the other jobs' expense. Measure on a quiet machine, and run it more than once.

## Further reading

This lesson started from my series [Ladle & Loom Scales
Up](https://www.bobbyencoded.com/blog/2025/07/01/ladle-and-loom-scale-problem), which walks the same shop through
scaling problems one post at a time. Later posts in that series cover retries, backpressure, rate limiting and tail
latency, without the agent.

Rate-limit rules from Anthropic's "Rate limits" and "Claude API errors" docs and OpenAI's "Rate limits" guide (read
2026-12-06). Multi-agent token numbers from Anthropic, "How we built our multi-agent research system" (13 June 2025).
