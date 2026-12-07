# 14 · Long-running work

Read with: [Long-running work](https://bobbyencoded.com/blog/2026/12/06/building-ai-agents-14-long-running)

## When a job is long, or the hour is busy

Two things change when an agent runs longer or busier. Long jobs outgrow one context window and one process, so the
agent has to plan, replan when a step fails, and keep its progress outside memory. Busy periods hit the provider's
rate limits, and naive retries make it worse.

## A report on Friday, then a sale

Every Friday the agent writes the supplier a damage report, and this Friday the payments service is down. Then a sale
brings 400 tickets in an hour. This section replans around the failure, keeps a job going across days, and keeps one
busy customer from slowing everyone else.

## A plan, a notebook and a queue

Most agents answer one message. Some jobs take many steps, hours or
days: a weekly report, a backlog of tickets. This section adds the two things those jobs need on top of section 12's
harness: a plan that changes when a step fails, and state that lives in files, so the work survives a full context
window and the end of the day. Then it turns the other way: not one long job, but 400 short ones arriving in the same
hour, and what the provider's rate limits do to them.

| Lesson | What it adds | Files |
|---|---|---|
| Planning with replanning | Keep what's done, swap a failed step, or hand over with the work attached | `planner.py` · `run.py plan` |
| A job longer than a context window, and a day | todo.md and notes.md as memory, compaction, resuming in a new process | `longrun.py` · `run.py backlog [--local] [--crash-at N]` |
| Sale day: 400 tickets at once | A simulated hour against a provider's limits: a queue, token buckets, retries with a budget, fair turns, the cheap route, durable state; ramp limits, cache-aware limits, a spend cap; compound reliability | `saleday.py` · `run.py saleday [--local]` |

C# files: `Planner.cs`, `LongRun.cs`, `SaleDay.cs`, `Program.cs`, `Tests.cs`.

## Run it

```bash
cd section-14-long-running/python
uv run run.py plan
uv run run.py backlog
uv run run.py backlog --crash-at 4   # stops after ticket 4; run it again and it resumes (files in ./backlog-job)
uv run run.py backlog --local        # the same backlog on Gemma through Ollama, each ticket in section 11's harness
uv run run.py saleday                # the sale-day simulation, before and after each fix
uv run run.py saleday --local        # 20 tickets at concurrency 1, 2 and 4 on Gemma, timed
uv run tests.py

cd ../csharp
dotnet run -- plan            # same output; backlog [--local] [--crash-at N] | saleday [--local] | --test
```

`backlog` on its own runs in a temporary folder, two working days in one process. With `--local` or `--crash-at`, the
job lives in `./backlog-job` (todo.md and notes.md), which outlives the process: run the same command again and it
picks up at the first unticked ticket. Once every ticket is done, the next run starts fresh.

### On a real model (`backlog --local`)

`work_day` takes the model as its `handle`, so `--local` passes section 12's harness with section 12's real-model adapter
(`real_model.py`, imported through `building_on.py`) instead of the scripted stand-in. The context budget, the
compaction and the notes are the same code; only the answers change.

One run of gemma4:e4b-it-q4_K_M on 2026-12-06, killed and resumed (`uv run run.py backlog --local --crash-at 4`,
then `uv run run.py backlog --local`), trimmed:

```
== a fresh start in backlog-job/: 24 to do
  T01 maya  Where is order 2718?                                     → Order 2718 is currently in transit and is e…
  T02 maya  Order 3141 arrived cracked, can I get a refund?          → I have submitted a refund request for order…
  ...
  T04 maya  Is order 2718 late? Where is it?                         → Order 2718 is currently in transit and is e…
  crashed after T04 (--crash-at 4): run the same command again to resume
== resuming: a new process reads backlog-job/todo.md and notes.md, 20 to do
  T05 leo   Order 1618 arrived broken, refund please.                → I'm sorry to hear your order arrived broken…
  T06 maya  Following up: order 3141 arrived cracked, refund please. → already requested (T02); not asked again
  ...
    compact: context at 106 tokens; T05-T10 summarised to notes.md
  ...
== 20 tickets this run, 3 compactions, 7 repeat refund requests caught by notes.md
  backlog-job/notes.md
    refund requested: 3141 on T02
    compacted: T05-T10 done
    compacted: T11-T16 done
    compacted: T17-T22 done
```

The second process started at T05, and the one refund line written on T02 before the crash stopped all seven repeat
requests after it. Gemma's answers are longer than the stand-in's, so the working context filled after six tickets
instead of seven: three compactions in the resumed run.

## Sale day: 400 tickets at once

The backlog is one long job. A sale is hundreds of short ones in the same hour, and together they run into the
provider's rate limits. `saleday.py` simulates that hour. Asking again right away gives 1,476 refusals and 136 failed
tickets. With a queue, token buckets, fair turns and a cheaper route for simple tickets, it is 0 refusals and 1 failed
ticket. Each step with its numbers, three more cases from the providers' docs, and the same thing timed on Gemma: [sale
day](guide/sale-day.md).

## How it works

- Write the plan down. A plan is a list of steps with the tool each one uses, so it can be shown, checked and
  changed. A fixed plan dies at the first failed step.
- Replan, don't restart. Keep the finished steps, swap the failed one for an alternative, and carry on. With no
  alternative, stop and hand the job to a person *with the finished work attached*.
- Files are the memory, not the context. The job is a checklist in `todo.md`; what's been done and learned goes in
  `notes.md`. The context holds only recent work.
- Compact before you run out. When the working context passes its budget, write a one-line summary to the notes
  and start a fresh context. Nothing important lived only in the context, so nothing is lost.
- Resume, and never repeat a side effect. A new process reads the two files and continues at the first unticked
  item. The notes record that order 3141's refund was already requested, so seven later tickets asking again don't
  queue it twice (section 8's idempotency, across days).
- Many jobs at once hit the provider's limits, not yours. Requests, input tokens and output tokens per minute, per
  model class. A queue caps what's in flight; token buckets on your side, set to the provider's limits, stop the 429s
  before they happen. They're two different fixes.
- Retry with jitter, honour retry-after, and budget the retries. Naive retries turn a few 429s into a storm. And
  never retry a spend-cap 429: it has no `retry-after`, and nothing changes until a person acts.
- Count what the provider counts. On Anthropic cached reads don't count toward the input limit, so a cache-aware
  bucket gets more through; on OpenAI they do. Ramp up after a quiet spell instead of jumping to the limit.
- Every step is a chance to fail. 0.95 per step is about 0.60 over ten steps. Fewer calls per ticket (the cheap
  route for simple tickets) helps reliability, cost and latency at once.
- The vendors. Anthropic's guidance for long-running agents, Claude's compaction and memory tool, LangChain's Deep
  Agents (a to-do list plus a file system), and Microsoft's workflow checkpoints all follow this shape.

## Choices for long jobs and busy hours

| Decision | Why |
|---|---|
| The plan is written down as steps, each with its tool | It can be shown, checked and changed |
| When a step fails, replan around it and keep the finished steps | Restarting throws away work that was already right |
| Progress lives in files, a to-do list and notes. The context holds only recent work | A long job outgrows one context window and one process |
| Compact before the context runs out | Nothing important lived only in the context, so nothing is lost |
| The notes record every side effect already requested | Seven later tickets about the same order must not queue the refund again |
| A queue caps what is in flight, and token buckets match the provider's limits | They stop the 429s before they happen, and they are two different fixes |
| Retries use jitter, honour `retry-after` and have a budget. A spend-cap 429 is never retried | Naive retries turn a few 429s into a storm, and a spend cap changes only when a person acts |
| Simple tickets take the route with fewer model calls | 0.95 per step is about 0.60 over ten steps |
| When an alternative gives a different answer, the result says so | A replan should not hide a failure you need to hear about |

## When a single run is enough

Don't use a plan, a todo file and compaction for a job that fits in one context window and one sitting: a single
agent run is simpler and easier to debug. Reach for this when the work outlasts the window, the process or the
day. And don't replan around a failure you should hear about: if the alternative gives a different answer (an export
from yesterday instead of live payments), say so in the result.

Don't build the queue, buckets and fair turns for a shop that sends a few hundred requests a day: one agent and
the SDK's own retries are enough until the provider's 429s show up in your logs. And when the work can wait an hour,
send it through the provider's batch API instead (half price, and on Anthropic not subject to ramp limits).

## Try it

- Kill it and resume it. Run `uv run run.py backlog --local` and press Ctrl-C after ticket 4 (or run
  `uv run run.py backlog --crash-at 4`, no model needed). Run the same command again. Open `backlog-job/notes.md`: it
  resumed at T05, and order 3141's refund was requested once, on T02, however many tickets asked again. Ctrl-C can
  land after a refund was requested but before its ticket was ticked; the rerun does that ticket again, and notes.md
  is what stops a second refund.

- In `longrun.py`, set `CONTEXT_BUDGET` to 40 and run `uv run run.py backlog`. The job compacts 10 times instead of
  2, and notes.md still catches all 7 repeat refund requests.
- In `planner.py`, set `ALTERNATIVES = {}` and run `uv run run.py plan`. With no alternative for the payments API,
  the replanning run stops at step 2 and hands over step 1's result.
- In `saleday.py`, set `CHATTY_TICKETS` to 6 and run `uv run run.py saleday`. Without Leo's flood, the fair turns
  row changes nothing (29.8 s at p95 either way): fairness matters when one customer can fill the queue. Then set
  `WORKERS = 4`: the queue row still has over 1,600 429s, because a concurrency limit isn't a rate limit.

## On Azure and AWS

You built this by hand so you know what it does. In a cloud account, these do the same job
(checked 2026-12-06; names change, so check the link):

| Built here | Azure | AWS |
|---|---|---|
| todo.md, notes.md, compaction and resume | Agent Framework's [Harness Agent](https://learn.microsoft.com/en-us/agent-framework/concepts/harness) (compaction and file memory; some parts still experimental), hosted on Durable Functions | [AgentCore Runtime](https://docs.aws.amazon.com/bedrock-agentcore/latest/devguide/agents-tools-runtime.html): sessions up to 8 hours on microVMs or 14 days on Instances; [session storage](https://docs.aws.amazon.com/bedrock-agentcore/latest/devguide/runtime-filesystem-configurations.html) is preview, or mount your own S3 or EFS |
| Sale day: a queue, a concurrency limit, the provider's limits | [Container Apps scaling](https://learn.microsoft.com/en-us/azure/container-apps/scale-app) on queue length (KEDA, with a Service Bus queue); [API Management token limits](https://learn.microsoft.com/en-us/azure/api-management/genai-gateway-capabilities) | an SQS queue feeding ECS Express Mode, or [Lambda reserved concurrency](https://docs.aws.amazon.com/lambda/latest/dg/lambda-concurrency.html); [Bedrock quotas](https://docs.aws.amazon.com/bedrock/latest/userguide/quotas.html) on tokens per minute |

What stays yours on any cloud: what goes in the notes, when to compact, and never repeating a refund after a resume,
the retry budget and per-customer fairness.

Next: [section 15, frameworks](../section-15-frameworks/README.md).
