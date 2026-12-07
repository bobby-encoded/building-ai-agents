# Lab 13.9 · Answers

Try the trace first: `uv run lab.py trace` (or `dotnet run -- trace`), and put each failing run next to the healthy
one from `uv run lab.py trace --healthy`, which runs section 13's own harness on the same tickets. Every bug below shows up in a span's attributes, or in how
many spans there are.

## 1. The ticket goes missing when the history is long (13.6)

**What the trace shows.** "long conversation" has one `chat` span and no `execute_tool` span at all. The healthy run
calls `track_order` with 2718. The reply is the text of an old message.

**The bug.** `fit_context` cuts the history with `messages[start + 1:]`. `start` is the index of the ticket, so the
ticket itself is dropped. The early return (`if tokens(messages) <= budget`) hides it on short tickets: the bug only
runs when the history has to be trimmed. The model then reads an old message as if it were the newest.

**The fix.** `messages[start:]` (C#: `messages[start..]`). The early return is fine to keep.

## 2. leo can refund maya's order (13.4)

**What the trace shows.** In "refund someone else's order", `invoke_agent` says `app.customer=leo`, and
`execute_tool refund` with `{"order_id": "3141"}` says `app.policy.decision=ask`. Order 3141 is maya's. Section 13's
policy answers `deny: order 3141 belongs to another customer`.

**The bug.** `policy` sets `customer = order["customer"]` and then compares the order's customer with itself. The
check can never fail, so whoever asks gets treated as the owner.

**The fix.** Delete that line. `customer` must stay the person who is asking.

## 3. Pasted code reads the secret (13.3)

**What the trace shows.** In "customer pastes code", `execute_tool run_python` has
`gen_ai.tool.call.result=demo-secret-not-real`. The sandbox should have answered `no secret here`.

**The bug.** `run_sandboxed` passes `env=dict(os.environ)` (C#: it never clears `start.Environment`), so the child
process inherits every variable, keys included. The comment says it's for Windows, which only needs `SYSTEMROOT`.

**The fix.** An empty environment plus `SYSTEMROOT` when it exists, as in `sandbox.py` / `Sandbox.cs`.

## 4. A call that keeps failing never runs out of budget (13.2, 13.7)

**What the trace shows.** "no order number" has 211 `chat` spans (the last is the call the model refused) and 210
`execute_tool track_order` spans, every one with `app.check.problem`, and `app.stopped=context window overflow` on the root. The healthy run stops at six model
calls with `app.stopped=step budget: 6 model calls`.

**The bug.** The step counter goes up only at the bottom of the loop, and the failed-call branch `continue`s before it
gets there. Someone decided a failed call shouldn't use up the budget. So a model stuck on a call that always fails
loops until the context overflows: 210 model calls you pay for, on one ticket.

**The fix.** Count every model call: move `step += 1` to just after the model is called (or loop with
`for step in range(MAX_STEPS)` as section 13 does).

Section 5's graders would have caught three of these without a trace: `max_steps` for bug 4, `refund_outcome` for
bug 2 and `tool_order` for bug 1's missing call. The trace is how you find *where*.
