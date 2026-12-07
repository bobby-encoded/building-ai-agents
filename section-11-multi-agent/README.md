# 11 · Multi-agent

Read with: [Multi-agent](https://bobbyencoded.com/blog/2026/12/06/building-ai-agents-11-multi-agent)

## One agent, or several

A multi-agent system splits a job across several agents with their own instructions and tools. Both Anthropic and
OpenAI say to get the most out of one agent first, because several agents cost several times the tokens. Split when
the instructions or the tools have grown past what one agent handles well.

## Three designs, the same tickets

Ladle & Loom tries a router and a supervisor on the same tickets as a single agent, and measures tickets right, model
calls and cost for each. This section shows when splitting pays, and how to keep each agent to only the tools its job
needs.

## What you compare

Multi-agent systems are popular; they're also more calls, more latency, more places to
fail, and harder to debug. This section answers the real question for Ladle & Loom: one agent, or several? It
compares three designs on the same tickets, shows what happens when one agent in a team fails halfway, and gives
each specialist only the tools its job needs, so a confused specialist can't reach past its own work.

| Topic | Files |
|---|---|
| How many agents do I need? | `agents.py: generalist` |
| A router to specialists | `agents.py: routed` |
| A supervisor and handoffs | `agents.py: supervisor, handoff_note, TOOLS_FOR, call_tool` |
| Shared state and failure | `agents.py: Shared, Faults, specialist` · `compare.py failure` |
| Measure the trade-off | `compare.py` · `compare.py --local` · `local_agents.py` |

C# files: `Agents.cs`, `LocalAgents.cs`, `Program.cs`, `Tests.cs`. The designs are graded with section 5's graders,
imported rather than copied: `python/building_on.py` puts section 5's folder on the import path, and the `.csproj`
compiles section 5's `Graders.cs`.

## Run it

```bash
cd section-11-multi-agent/python
uv run compare.py                    # the trade-off table, offline
uv run compare.py --local            # the same nine tickets, the designs driven by Gemma through Ollama
uv run compare.py failure            # a specialist fails after the refund, then one that stays down
uv run compare.py failure --local    # one two-part ticket through Gemma's supervisor, every handoff printed
uv run tests.py

cd ../csharp
dotnet run                   # same output; dotnet run -- --local | failure [--local] | --test
```

```
design       answered   calls  tokens    cost $  latency
generalist   9/9           19   46956   0.10303    22.8s
router       7/9           17    8458   0.01027    10.0s
supervisor   9/9           28   19135   0.04197    28.0s
```

These are **offline estimates**: each agent is a stand-in that reports what a real call would cost. "Answered" is
graded with section 5's graders on nine tickets: the reply has what it must (`contains`), a refund happened only when
it should (`refund_outcome`), and every refund was for an order this run looked up, for the total the lookup returned
(`arguments`). The stand-ins follow rules, so they show the shape of the trade-off, not which design answers better.

### On a real model (`compare.py --local`)

`local_agents.py` (`LocalAgents.cs`) runs the same three designs with Gemma making the decisions, through the same
OpenAI-compatible call as section 1. The shop, the tools, `TOOLS_FOR`, `call_tool` and `handoff_note` are this section's
own. The generalist gets both tools and the whole ticket. The router asks Gemma for one word, refunds or shipping,
and hands the ticket to that specialist with only its tools. The supervisor asks Gemma to split the ticket into jobs,
gives each specialist a handoff note and only its tools, and asks Gemma to write the reply from their answers.
Tokens and latency are measured. The cost is $0 on your machine; the last column prices the same tokens at the Claude
tiers in `agents.py` (fast for the router and shipping, smart for the rest), as an estimate.

One run of gemma4:e4b-it-q4_K_M on 2026-12-06 (`uv run compare.py --local`):

```
  design       answered   calls  tokens  latency      cost  at Claude rates
  generalist   8/9           21   11713   458.0s  $0 local         $0.06870
  router       7/9           29   10575   706.8s  $0 local         $0.03724
  supervisor   9/9           45   21513   885.7s  $0 local         $0.11018
```

The misses were real ones. The generalist and the router both left out where order 2718 is on ticket 8 ("Order 2718
is late and order 3141 came cracked"). On the two-part ticket 3, the router sent the whole ticket to the shipping
specialist, which has no refund tool, and it replied "I have processed a refund for Order 3141": a claim with no tool
call behind it, caught by `refund_outcome`. The supervisor answered all nine, with the most calls.

What differed from the offline table: the supervisor still answers best, but it isn't cheaper than the generalist
here, because these real prompts are a few hundred tokens, not the 2,400-token generalist the stand-in assumes. The
latency column is long because other jobs were using the same Ollama during the run; compare the designs with each
other, not with your own numbers. Your run will differ too: that's why the graders, not the table, decide.

Anthropic saw the same shape at scale. In [How we built our multi-agent research
system](https://www.anthropic.com/research/multi-agent-research-system) (13 June 2025): "In our data, agents typically
use about 4× more tokens than chat interactions, and multi-agent systems use about 15× more tokens than chats." Here
the supervisor made 28 calls to the generalist's 19 offline, and 45 to 21 on Gemma: more agents, more calls, every
time.

`uv run compare.py failure --local` sends ticket 3 through Gemma's supervisor and prints every handoff and tool call.
In one run (2026-12-06), each specialist did the other one's half as well, because "their words" carries the whole
ticket, and the shipping specialist wrote "A refund has been processed for Order 3141". It can't refund anything;
`call_tool` would have refused. A specialist's reply is a claim, and the trajectory is the proof.

## How it works

- Usually one is enough. One agent with good tools (sections 1 and 8) handles most support work. Reach for more
  when one prompt has to hold so many tools and policies that it gets expensive or confused, when parts of the work
  need different permissions, or when parts can run in parallel.
- A router is cheap, and narrow. A small classifier picks one specialist. Great for one-question tickets; a
  two-part ticket loses its second half.
- A supervisor splits, delegates and checks. It costs more calls than a router, but each specialist's prompt is
  small and focused, so here it still costs less than one huge generalist.
- Hand off a note, not the whole transcript. Customer, task, order, their words: what the specialist needs, and
  nothing that would distract it or leak.
- Hand off fewer tools, too. Each specialist gets only the tools its job needs, a subset of the team's:
  `TOOLS_FOR` gives the shipping specialist `lookup_order` and nothing else. `call_tool` enforces it in code, so a
  specialist that's confused, or talked into it, can't refund anything; the test
  `test_a_specialist_cannot_call_a_tool_outside_its_set` asks it to and checks nothing moved.
- Plan for a specialist to fail. Retry once; keep what succeeded; send what still fails to a person. Shared
  state records what's done, so a retry after "it did the refund, then timed out" doesn't refund twice (the same
  idea as section 8's idempotency keys).
- Measure before you choose. Calls, tokens, cost, latency and accuracy, on the same tickets, for each design.
  Grade the trajectory as well as the reply: on a real model, a specialist with no refund tool still said it refunded.

## What the measurements decided

| Decision | Why |
|---|---|
| One agent until the prompt or the tools outgrow it | Several agents cost several times the tokens, and every handoff can lose context |
| A router for one-question tickets, a supervisor when a ticket has parts | A router is cheap, and it drops the second half of a two-part ticket |
| Hand off a short note, not the whole transcript | The specialist gets what it needs and nothing that would distract it or leak |
| Each specialist gets only the tools its job needs, enforced in code | A specialist that is confused, or talked into it, can't refund anything |
| A failed specialist is retried once, what succeeded is kept, and the rest goes to a person | One failure should not lose the whole ticket |
| Shared state records what is done | A retry after "it did the refund, then timed out" must not refund twice |
| Each design is measured on the same tickets, and the path is graded as well as the reply | On a real model, a specialist with no refund tool still said it refunded |

## When to stay with one agent

Don't split an agent because a diagram with five boxes looks better than one with a single box. If one prompt holds
your tools and policies without getting slow, expensive or confused, keep one agent: every extra agent is another
call, another handoff that can lose context, and another place to fail. And don't add a router when most tickets ask
two things at once; it answers the first half and drops the rest.

## Try it

- In `agents.py`, change the generalist's prompt from 2400 tokens to 8000 in `PROMPT_TOKENS` (a generalist that has
  grown lots of tools) and run `uv run compare.py`. Its cost goes from about 0.103 to 0.316 dollars, while the
  supervisor stays at 0.042. At what prompt size would you split it?
- Break the handoff. In `handoff_note`, return only `f"customer={customer}; task={kind}"`: the kind of short note
  someone writes to save tokens, without the order number or the customer's words. Run `uv run compare.py failure`
  (or `failure --local` with Ollama). The specialists ask the customer for an order number they already gave. The
  printed `handoff` lines are your trace: find the one that lost the number, put it back, and add a test that the
  note carries the order (`test_handoff_note_carries_what_the_specialist_needs` is a start).
- In `compare.py`, change `Faults(broken={"shipping"})` to `Faults(flaky={"shipping"})` and run
  `uv run compare.py failure`. The shipping specialist fails once, the retry works, and nothing goes to a person.

## On Azure and AWS

You built this by hand so you know what it does. In a cloud account, these do the same job
(checked 2026-12-06; names change, so check the link):

| Built here | Azure | AWS |
|---|---|---|
| A router and a supervisor with handoffs | [Microsoft Agent Framework workflows](https://learn.microsoft.com/en-us/agent-framework/overview/) for multi-agent orchestration | your own agents on [AgentCore Runtime](https://docs.aws.amazon.com/bedrock-agentcore/latest/devguide/agents-tools-runtime.html). Not Bedrock's multi-agent collaboration: Bedrock Agents is now [Agents Classic](https://docs.aws.amazon.com/bedrock/latest/userguide/agents-classic-maintenance-mode.html), closed to new customers since 30 July 2026 |

What stays yours on any cloud: the handoff note, the tools each specialist gets, the refund's idempotency key, and
the evals that say whether more agents answered better.

Next: [section 12, the harness](../section-12-harness/README.md).
