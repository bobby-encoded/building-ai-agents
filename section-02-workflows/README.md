# 2 · Workflows

Read with: [Workflows](https://bobbyencoded.com/blog/2026/12/06/building-ai-agents-02-workflows)

## Let your code choose the steps

In an agent, the model chooses the steps. In a workflow, your code chooses the steps and the model does each one.
Workflows are cheaper, faster and easier to test, so when you can write the steps down in advance, use a workflow and
save the agent for tickets where the next step depends on what the last one found.

## Monday's queue

Monday's queue at Ladle & Loom has a cracked order, a double charge, a shipping question, a card number pasted into a
ticket and a checkout outage. Sending all of it to one agent on the biggest model pays top price for "Do you ship to
Canada?". This section sorts the queue with five workflow patterns instead.

## The patterns you build

Section 1 built an agent: the model decides which tool to call next. Most production systems don't need
that much freedom. In a **workflow**, your code decides the path and the model fills in the steps. That's
cheaper, faster and far easier to test.

This section builds the five workflow patterns from Anthropic's *Building effective agents*, against the
same shop's support queue, in Python and C#:

| Lesson | Pattern | Files |
|---|---|---|
| Prompt chaining with a gate | extract → **code gate** → draft → **code gate** | `patterns.py` · `Patterns.cs` |
| Routing | a cheap classifier picks the handler **and the model tier** | same |
| Parallelization | sectioning (guardrail beside the answer) and voting | same |
| Orchestrator-workers | the model writes the plan, code runs the workers in parallel | same |
| Evaluator-optimizer | a writer and a judge in a loop, **with a round cap** | same |
| What a framework buys you | the chain and the router as Microsoft Agent Framework workflows (C#) | `csharp/Maf.cs` |

## Run it

```bash
# Python
cd section-02-workflows/python
uv run main.py                 # all five patterns, offline
uv run main.py route           # one pattern: chain | route | parallel | orchestrate | evaluate
uv run tests.py
uv run main.py route --live    # real Claude

# C#
cd section-02-workflows/csharp
dotnet run
dotnet run -- route
dotnet run -- maf              # the same patterns in Microsoft Agent Framework
dotnet run -- --test
dotnet run -- route --live
```

Every pattern ends with a cost line, for example `6 model calls (4 fast, 2 smart)`. Watch that number:
it's the price of each pattern.

## How it works

- Gates are code, not models. A gate is an `if` statement: does the JSON parse, is the reply short,
  does it name the order? It's free, instant and testable. When the first gate fails, the expensive step
  never runs.
- Routing is a cost lever. The classifier runs on the fast model. General questions stay on the fast
  model; refunds and technical tickets (which need step-by-troubleshooting) go to the smart one. An unknown
  label falls back to a safe default instead of crashing.
- Parallel is one line. `asyncio.gather` in Python, `Task.WhenAll` in C#. Sectioning runs *different*
  jobs at once (a guardrail beside the answer: you wait for the slower one, not both). Voting runs the
  *same* job several times and takes the majority. The test proves the calls really overlap.
- A plan from a model is input. The orchestrator's plan is parsed and checked like any user input:
  a JSON array of strings, capped at five tasks.
- Every loop needs a stop sign. The writer and judge loop stops after three rounds and hands the
  ticket to a person, whatever the judge says.
- A reply can't claim an action no tool took. No tool runs in this section, so the judge fails any draft that
  says "We've refunded the full $64.50". The writer promises instead: "Once a person on our team approves it, we'll
  refund the full $64.50." A test feeds the judge the false claim and checks it fails.
- A framework buys you a graph. this section rebuilds the chain and the router in Microsoft Agent
  Framework. The behaviour is the same; what you gain is named steps you can watch, and checkpoints that save
  progress between steps so a run can stop and resume. For a few lines of `if`/`else`, plain code is often the better choice. (MAF also has a
  Python package; this lesson shows the C# one.)

## What the offline stand-in proves

The offline model follows simple rules keyed on the instructions (classify, vote, judge…), so every
pattern runs for free and gives the same output in both languages. It proves the plumbing: which calls run,
in what order, in parallel or not, and where code stops them. It says nothing about how well a real model
classifies or writes. Run with `--live` to see that; measuring it properly takes a golden set of tickets and
graders, which come a few sections on.

## What we chose, and why

| Decision | Why |
|---|---|
| Write the steps in code wherever they are known in advance | A workflow is cheaper, faster and easier to test than an agent choosing its own steps |
| Gates are plain `if` statements, never model calls | They are free and instant, and when the first gate fails the expensive step never runs |
| The classifier runs on the fast model, and only refunds and technical tickets go to the bigger one | Routing is where most of the saving is |
| An unknown label falls back to a safe default | A new kind of ticket should not crash the queue |
| A plan written by a model is parsed and checked like any user input, and capped at five tasks | It is text from a model, so it can be wrong or far too long |
| The writer and judge loop stops after three rounds and hands the ticket to a person | Every loop needs a way out |
| A reply can't claim an action that no tool took | The customer would be told about a refund that never happened |

## When a workflow is the wrong fit

Don't build a workflow when one model call does the job: a chain of three calls for "what are your opening hours?"
is three times the cost for the same answer. And don't force a workflow onto a task whose steps you can't know in
advance, like a refund that depends on what the order lookup says. That's where the agent from section 1 earns its
extra calls.

## Try it

- Run `uv run main.py` and sort the five patterns by their cost line. Which is cheapest, and which would you use for
  a ticket queue of 10,000 a day?
- In `patterns.py`, change `max_rounds: int = 3` to `2` (in C#, `int maxRounds = 3` in `Patterns.cs`) and run
  `evaluate`. The judge never says PASS, and the ticket goes to a person instead of looping.
- In C#, run `dotnet run -- chain route`, then `dotnet run -- maf`. Same answers, but in the MAF version every
  step reports its name as it finishes. Is that worth a framework for two patterns?

## On Azure and AWS

You built this by hand so you know what it does. In a cloud account, these do the same job
(checked 2026-12-06; names change, so check the link):

| Built here | Azure | AWS |
|---|---|---|
| Chaining, routing and parallel calls as a graph | [Microsoft Agent Framework workflows](https://learn.microsoft.com/en-us/agent-framework/overview/), the same graphs as 2.6, hosted. (Foundry retired its [visual workflow designer](https://learn.microsoft.com/en-us/azure/foundry/agents/concepts/workflow) on 1 December 2026; a workflow written for Agent Framework still runs there as a hosted agent.) | Step Functions: Choice for routing, Parallel and Map for fan-out, with a [Bedrock model call](https://docs.aws.amazon.com/step-functions/latest/dg/connect-bedrock.html) as a step |

What stays yours on any cloud: the code gates between steps, and the round cap on the writer and judge.

Next: [section 3, rag with citations](../section-03-rag/README.md).
