# 8 · Human in the loop

Read with: [Human in the loop](https://bobbyencoded.com/blog/2026/12/06/building-ai-agents-08-human-in-the-loop)

## Waiting for a person, maybe for days

Some actions are too risky for an agent to take alone, and a refund is both irreversible and money. Adding a person
sounds simple, but the wait can take days, the process restarts in between, the customer needs to know what's
happening, and the refund must never happen twice.

## A refund, and a restart overnight

Maya's refund is waiting for the support lead, who won't see it until tomorrow. Overnight a deploy restarts the
program. This section's agent comes back exactly where it was, waits for the decision, and pays once. Then it shows
how much an agent should do on its own: suggest, approve or act.

## An agent that survives the wait

A real refund agent doesn't finish in one go. It looks up the order, checks the policy, then **waits for a
person to approve the refund**, maybe for days. Meanwhile the process restarts, a deploy happens, the model
returns "overloaded", and the email after the refund fails for good. This section makes Ladle & Loom's refund
agent survive all of it: **no lost work, never a second refund, and a person told when a step can't finish.**

It's built in two styles, one per language, because you'll meet both:

| | Python: **journal and replay** | C#: **checkpoint and restore** (Microsoft Agent Framework) |
|---|---|---|
| What's stored | every step's result, in order | a snapshot of the workflow after each step |
| How it resumes | re-run the code from the top; recorded steps return their saved result | load the latest snapshot and carry on |
| The rule | the agent code must be deterministic (no clock, no random outside steps) | executor ids and the workflow's shape must match the checkpoint |
| Also works this way | Durable Functions, Temporal | MAF workflows, LangGraph checkpointers, Step Functions |

Both need the same third piece: **idempotency keys**, because a crash between "did it" and "wrote it down"
repeats the step. A key only knows one call, though. A second ticket about the same order is a new call with a new
key, so the refund tool also enforces a business rule in the database: **one refund per order**.

| Topic | Files |
|---|---|
| Journal and replay, in Python | `python/engine.py`, `python/refund_agent.py` |
| Checkpoint and restore, in C#: supersteps, a request port, and reading the checkpoints | `csharp/RefundWorkflow.cs`, `csharp/Program.cs` (`status`) |
| Idempotency keys, one refund per order, and when a later step fails for good | `issue_refund`, `record_side_effect`, `run_or_hand_off` · `IssueRefund`, `RecordSideEffect`, `HandToPerson` |
| Waiting days for approval, with a deadline | `Context.wait_for_event`, `durable.py tick` · `Desk.ParkUntilDeadline`, `dotnet run -- tick` |
| Kill it on camera | `--crash-at` · `--crash-in` |
| What the customer sees while it waits | `customer_message` · `CustomerMessage` |
| What the approver sees | `approval_request`, `durable.py review` · `Desk.ApprovalRequest`, `dotnet run -- review` |
| How much it does on its own: suggest, approve or act | `autonomy/python/autonomy.py` · `autonomy/csharp/Autonomy.cs` |

## Run it

```bash
# Python: journal and replay
cd section-08-human-in-the-loop/python
uv run durable.py run --run-id demo                  # parks, waiting for approval
uv run durable.py review demo                        # what the approver sees
uv run durable.py approve demo --crash-at 7          # approve, then die right after the refund
uv run durable.py resume demo                        # replays, the refund is NOT repeated
uv run durable.py ledger                             # one refund, one email
uv run durable.py status demo                        # the journal
uv run durable.py run --run-id again --ticket "Order 3141 came cracked. Sending this again in case the first one got lost."
uv run durable.py approve again                      # approved too, but order 3141 is refunded once
uv run durable.py ledger                             # still one refund
uv run durable.py run --run-id late
uv run durable.py tick --pretend-days 4              # nobody answered for 4 days: timed out, no refund
uv run durable.py status                             # every run, and the deadline of any that wait
uv run durable.py reset                              # a clean ledger: order 3141 is already refunded
uv run durable.py run --run-id mail
uv run durable.py approve mail --email-down          # the refund goes out, the email fails 3 times
uv run durable.py review mail                        # the job left for a person, with the refund reference
uv run tests.py

# C#: checkpoint and restore
cd section-08-human-in-the-loop/csharp
dotnet run -- run --run-id demo
dotnet run -- review demo
dotnet run -- status demo                            # the checkpoints, and the conversation each one holds
dotnet run -- approve demo --crash-in issue_refund
dotnet run -- resume demo
dotnet run -- ledger
dotnet run -- run --run-id again --ticket "Order 3141 came cracked. Sending this again in case the first one got lost."
dotnet run -- approve again
dotnet run -- ledger
dotnet run -- run --run-id late
dotnet run -- tick --pretend-days 4
dotnet run -- status
dotnet run -- reset
dotnet run -- run --run-id mail
dotnet run -- approve mail --email-down
dotnet run -- review mail
dotnet run -- --test
```

Commands are on separate lines on purpose: Windows PowerShell 5.1 doesn't support `&&`.

Add `--flaky` to `run` and the stand-in model returns "529 overloaded" twice per turn: watch the retries.
Add `--live` to `run` and Claude drives the agent instead (it needs `ANTHROPIC_API_KEY`, read from `.env` at the
repo root like every other section). The mode is saved with the run, so `approve`, `resume` and `tick` carry on
the way the run started. The durability works the same either way.

Both languages print the deadline as time left ("deadline in 3.0 days"), never as a date.

## How it works

- Journal every non-deterministic step. Model calls, tool calls, the clock and the approval are recorded
  as they finish. A model's answer is journaled too: on replay, the agent must see the same past, or it might
  take a different path through work that already happened.
- Resume is replay. Run the code again from the top. Recorded steps return instantly; real work starts at
  the first step with no record. If the code now asks for a different step at the same position, stop loudly:
  someone changed the code under a running agent.
- Steps are at least once, so side effects need idempotency keys. The key is the run id plus the model's
  tool-call id: both come from the journal, so a retry produces the same key. The payment ledger refuses a
  key it has seen and returns the first answer, like a payments API with an `Idempotency-Key` header.
- The key stops a retry; a business rule stops a second refund. Maya writes in twice about order 3141, and a
  person approves both tickets. Two runs, two keys, so the key alone would pay $64.50 twice. The refund tool
  claims the order first: `order_id` is the primary key of a `refunds` table, so the database refuses a second row
  for the same order. The claim and the ledger row are one transaction. The second
  run prints `refused refund: order 3141 already refunded under key demo:toolu_03`, the model is told, and Maya
  gets an email saying the order is already refunded. The rule sits in the tool layer, not the prompt: a model can
  be asked twice, a primary key can't be talked round. Once partial refunds exist, the rule becomes "refunded so
  far plus this amount must not exceed the order total", checked inside the same transaction.
- Waiting is a state, not a process. The run parks with its deadline saved and the process exits. An
  approval event, or the timer sweep after three days, wakes it up. The deadline is saved the first time the
  run parks, so a resume never moves it. Python keeps it in a `timers` table; C# keeps it on the run's row,
  and `tick` answers the parked request with "timed out", which the tool runner treats like a rejection.
- A checkpoint is a snapshot, a journal is a log. `durable.py status demo` lists every step and what it
  returned. `dotnet run -- status demo` lists every checkpoint MAF wrote (one per superstep) and the
  conversation it holds. The C# list repeats itself, because a checkpoint holds the whole state each time;
  the journal only ever appends.
- Check why the model stopped. A live reply with no tool calls isn't always a final answer. Both loops
  read `stop_reason`: `end_turn` is an answer, `max_tokens` or `refusal` stops the run and hands the ticket to
  a person, and `pause_turn` is sent back so the model can carry on. `max_tokens` is 16,000, section 1's number
  for an agent loop, because a model that thinks by default can use most of a small budget before it writes a tool
  call.
- When a later step fails for good, finish the job forward. The refund went out, then the confirmation email
  failed three times (`--email-down`). Retrying forever leaves the run stuck; undoing the refund punishes the
  customer for a mail outage. So the run records a "needs a person" job in the ledger with the refund reference
  (RF-3141), tells the model, and finishes. `review` shows the job instead of an approval card. This is the smallest
  piece of a **saga**: every step that can't be undone has a plan for when a later step fails, either an undo (a
  compensating action, like releasing a stock reservation) or a person who completes it. The outcome is journaled,
  so a resume never tries the email again.
- Retry only what's safe. Transient errors (429, 529, 5xx, timeouts) retry with exponential backoff and
  full jitter. A model call is always safe to retry; a tool with side effects only with an idempotency key.
- Tell the customer. While a person reviews the refund, the customer gets a clear message: what's
  happening, and when they'll hear back.
- Show the approver everything, on one screen. An approval is only as good as what the person sees. The card
  from `review` says what the agent wants to do and that it can't be undone, the agent's one-line reason, what
  the customer said (card numbers cut to the last four digits), the order, the policy line, a check that the
  amount equals the order total, and what approve, deny and no answer each do, with the time left. The reason comes
  from the model: `issue_refund` has a `reason` field "for the person who approves it". If a person has to open
  three other screens to decide, they'll approve without looking.
- A decision is recorded once. The first approve or reject wins. A second click, or a colleague answering the
  same request, prints "already approved by support-lead: nothing changed" and does nothing.

## How much it does on its own (`autonomy/`)

Asking a person before every refund is one setting, not the only one. `autonomy/` (Python and C#) makes the level a
setting per agent, kept in the company's list of agents, and turns it into the approve function section 1's loop
already calls before a refund:

```bash
cd section-08-human-in-the-loop/autonomy/python && uv run autonomy.py      # C#: cd ../csharp && dotnet run
```

```
  level    limit    who decided             money
  suggest           drafted for a person    no refund
  approve           a person said yes       REFUND order=3141 amount=64.50
  act      $100     the agent, on its own   REFUND order=3141 amount=64.50
  act      $50      a person said yes       REFUND order=3141 amount=64.50
```

Claude Code's [permission modes](https://code.claude.com/docs/en/permission-modes) work the same way, from plan mode
(propose only) to modes that act without asking. Move an agent up a level only when weeks of approvals show a person
never had to change its decisions, and keep the kill switch from section 6 to move it back down fast.

## How a second refund is ruled out

| Decision | Why |
|---|---|
| Every non-deterministic step is journaled, and resume is replay | After a restart the agent must see the same past, or it may take a different path through work already done |
| Side effects carry an idempotency key built from the run id and the tool-call id | Steps run at least once, so a retry must not pay twice |
| One refund per order is a primary key in the database | Two tickets about one order have two keys. A model can be asked twice, a primary key can't be talked round |
| Waiting is a saved state with a deadline, and the process exits | An approval can take days, and nothing should have to stay running for it |
| No answer by the deadline counts as a rejection | The safe default for money is no |
| When a later step fails for good, the run records a job for a person and finishes | Retrying forever leaves the run stuck, and undoing the refund punishes the customer for a mail outage |
| The approver sees everything on one screen | If a person has to open three other screens to decide, they approve without looking |
| A decision is recorded once: the first approve or reject wins | A second click or a colleague's answer must change nothing |
| The customer is told what is happening while a person reviews | Silence looks like the request was lost |

## When you don't need to save every step

- A run that finishes in seconds. If the agent answers a chat message and nobody waits on a person,
  a plain retry around the whole request is simpler. Reach for a journal or checkpoints when a run waits on
  someone, takes minutes, or has side effects you can't repeat.
- When you already run a workflow engine. Temporal, Durable Functions or Step Functions already do
  this. Put the model calls inside their activities instead of building a second engine.

## Try it

1. Crash the Python run at every step from 1 to 10 (`--crash-at N`) and check the ledger after each one.
   Which steps print `dedupe` on resume, and why only those?
2. In C#, rename the `ToolRunner` executor id, rebuild, and `resume` a parked run. Read the error: that's
   why executor ids must stay stable.
3. Change `APPROVAL_TIMEOUT_DAYS` / `ApprovalTimeoutDays` to 1 and run `tick --pretend-days 2`. Then
   approve a run that already timed out. What happens, and is that what you want?
4. Start a run with `--ticket "Order 3141 arrived cracked, my card is 4111 1111 1111 1234"` and `review` it. Then
   change the stand-in so it refunds $6.45 and look at the card's Check line.

## On Azure and AWS

You built this by hand so you know what it does. In a cloud account, these do the same job
(checked 2026-12-06; names change, so check the link):

| Built here | Azure | AWS |
|---|---|---|
| Journal, replay, kill it and resume | Durable Functions with [Durable Task Scheduler](https://learn.microsoft.com/en-us/azure/durable-task/scheduler/durable-task-scheduler); for agents, Agent Framework's [Durable Task extension](https://learn.microsoft.com/en-us/agent-framework/hosting/durable-extension) | [Lambda durable functions](https://docs.aws.amazon.com/lambda/latest/dg/durable-functions.html) (Python and .NET SDKs) |
| Waiting days for a person | an orchestration that waits for an external event | [Step Functions, wait for a task token](https://docs.aws.amazon.com/step-functions/latest/dg/connect-to-resource.html) (up to a year), or a durable function's wait |

What stays yours on any cloud: the idempotency key on the refund, the refund rules in the tool, and what the
approver sees on the card.

Next: [section 9, cost and reliability](../section-09-cost-and-reliability/README.md).
