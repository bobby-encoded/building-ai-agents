# Budgets in, model out

Part of [section 9, Cost and reliability](../README.md).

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

## The cost and latency table

Keep one table per feature, measured from your own traces, and update it when a model or a prompt changes:

| Route | Model | Median input / output tokens | Cache hit rate | p50 / p95 latency | Cost per 1,000 requests |
|---|---|---|---|---|---|
| general questions | fast | | | | |
| refunds | smart | | | | |
| … | | | | | |

Choosing a model: start with the most capable model at low effort and measure quality; then try the
smaller model on the routes where quality holds.

Thinking and effort. Current Claude models think adaptively: the model decides how much to think, and you steer it
with the `effort` setting (lower effort, fewer tokens, faster answers). The older fixed `budget_tokens` setting now
returns a 400 error on 4.7+ and 5.x models, so code copied from older examples breaks. Effort is one more column in
the table: measure quality and cost at two effort levels before you pick one. See [extended
thinking](https://platform.claude.com/docs/en/build-with-claude/thinking). Weigh quality, cost, latency, and data
rules (where the data may be processed). Open-weight or local models make sense when data can't leave your network, or
at very high volume on a narrow task; measure them on the same evals (section 5).

RAG or fine-tuning? Prompt and retrieve first: a better prompt and the right articles fix most answers, and
you can change them in a minute. Fine-tune only a small model doing one narrow, high-volume job (say, tagging every
ticket), and only after your golden set shows the prompt can't get there. Structured outputs now do what fine-tuning
was once used for, getting the format right. And raising effort now does what self-consistency voting (ask five
times, keep the majority) used to do, in one call.

Prices and limits change: check the provider's pricing page before you quote a number.
