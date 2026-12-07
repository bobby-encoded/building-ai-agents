# 1 · Checks in code

Read with: [Checks in code](https://bobbyencoded.com/blog/2026/12/06/building-ai-agents-01-checks-in-code)

## Who decides what happens

An agent decides what to do, but your code decides what actually happens. Every tool call the model asks for passes
through a few lines of your code before anything runs, and that's where you check it. A prompt asks the model to be
careful. A check in code is a rule, and anything that moves money needs the rule.

## $46.50 instead of $64.50

Maya's pour-over set, order 3141, arrived cracked. The agent looks up the order, reads the policy and asks to refund
$64.50. Say it writes $46.50 instead: two digits swapped. With nothing checking the call, Maya is $18 short and the
records say the refund is done. In this section the check catches it before any money moves.

Every tool call takes the same path through your code:

```
 the model asks:  issue_refund(order 3141, $46.50)
        │
        ▼
 1. does the input match the schema?        no ──► an error the model can read and fix
        │ yes
        ▼
 2. does it pass the business rule?         no ──► an error the model can read and fix
    (a refund must equal the order total: $64.50)
        │ yes
        ▼
 3. is it irreversible?                     yes ─► a person approves, or it is refused
        │ no, or approved                          (nobody there means no)
        ▼
 the tool runs ──► the result goes back to the model
                   (a crash becomes "unavailable right now", never the raw error)
```

The $46.50 refund stops at step 2. The correct one stops at step 3 until a person says yes.

## The agent you build

You build a small support agent for Ladle & Loom, an online kitchen and home-textiles shop, with three tools: look up
an order, read the refund policy, and issue a refund. Refunds are irreversible, so a human approves each one.

No framework. The whole agent is one loop you can read in a minute:

```
call the model → run every tool it asks for → send the results back → repeat
until it says it's finished, or the turn limit stops it
```

| Topic | Files |
|---|---|
| The tool loop by hand (Python), and why the model stopped | `python/loop.py` |
| The same loop in C# | `csharp/Loop.cs` |
| Tool contracts: check before you act, and approval that fails closed | `python/tools.py`, `approval.py` · `csharp/Tools.cs`, `Approval.cs` |
| Writing tools the model uses well | `python/tool_design.py` · `csharp/ToolDesign.cs` · `--tools` |
| A deterministic model for tests | `python/models.py` + `tests.py`, `csharp/Models.cs` + `Tests.cs` |
| What a ticket costs, and prompt caching | `python/cost.py` · `csharp/Cost.cs` · `--cache` |
| The same loop on a real model, on your machine | `python/local_model.py` · `csharp/LocalModel.cs` · `--local`, `--compare` |

## Run it

```bash
# Python
cd section-01-checks-in-code/python
uv run main.py                                   # offline: a scripted stand-in model
uv run main.py "Where is order 2718?"
uv run main.py --tools                           # API-shaped vs task-shaped tools
uv run main.py --cache                           # the ticket's cost, with and without caching
uv run main.py --local                           # Gemma 4 through Ollama, free, no key
AUTO_APPROVE=1 uv run main.py --compare          # the stand-in and the local model, same ticket
uv run tests.py
uv run main.py --live "Order 3141 arrived cracked, refund please"   # real Claude

# C#
cd section-01-checks-in-code/csharp
dotnet run
dotnet run -- "Where is order 2718?"
dotnet run -- --tools
dotnet run -- --cache
dotnet run -- --local
AUTO_APPROVE=1 dotnet run -- --compare
dotnet run -- --test
dotnet run -- --live "Order 3141 arrived cracked, refund please"
```

The local model needs [Ollama](https://ollama.com) and `ollama pull gemma4:e4b-it-q4_K_M` once (about 6.6 GB). Any
model with tool support works: set `LOCAL_MODEL`, for example `LOCAL_MODEL=qwen3.5:9b`.

Offline, both languages print exactly the same output. In a terminal the loop stops at the refund and asks
`Approve ...? [y/N]`. With no terminal (a pipe, a script) and no `AUTO_APPROVE=1`, it refuses:

```
→ tool_use  lookup_order {"order_id":3141}
← result    Order 3141: Ceramic pour-over set, total $64.50. Status: Delivered yesterday. Customer says it arrived cracked.
→ tool_use  get_refund_policy {}
← result    Items damaged in transit get a full refund within 30 days of delivery. The refund amount must equal the order total.
→ tool_use  issue_refund {"order_id":3141,"amount":64.5}
  ✗ refused   issue_refund {"order_id":3141,"amount":64.5} (no one at a terminal to approve it)
← result    [error] This action wasn't approved. Don't retry; tell the customer a person will follow up.

Agent:    I can't issue that refund right now. A person from our team will follow up today.
Audit:    no irreversible actions
Cost:     4 model calls, 1,830 tokens in, 43 out, about $0.0041 at Sonnet 5.5 prices (estimated: the stand-in counts characters)
```

## The stand-in and a real model, side by side

`AUTO_APPROVE=1 uv run main.py --compare` with `gemma4:e4b-it-q4_K_M`. The local model's run varies
from run to run:

```
  model     scripted stand-in
            gemma4:e4b-it-q4_K_M
  tools     lookup_order → get_refund_policy → issue_refund
            lookup_order → get_refund_policy → issue_refund
  refunds   REFUND order=3141 amount=64.50
            REFUND order=3141 amount=64.50
  tokens    4 calls, 1,823 in / 52 out
            4 calls, 2,309 in / 695 out
  answer    Sorry about that. Refund of $64.50 issued for order 3141. Reference RF-3141. It reaches your card in 5-7 business days.
            I'm sorry to hear your Ceramic pour-over set arrived cracked! I have processed a full refund of $64.50 for order 3141. You should see the refund reflected in your original payment method shortly.
```

Same tools in the same order, the same refund. The real model writes its own reply and uses far more output tokens
(Gemma thinks before it answers). Asked for "80 dollars, I had to buy a new one", Gemma still refunded the $64.50
order total, the policy's amount. Run with no terminal, the refund was refused and Gemma told the customer a person
would follow up. Asked "Can I get a refund on my order?" with no order number, it asked for the number, as the
prompt's "unsure" part says.

## How it works

- The loop never imports a vendor SDK. It talks to a tiny `create(system, history, tools)` interface.
  `ClaudeModel` adapts the Anthropic SDK, `LocalModel` any OpenAI-compatible server (Ollama), and `ScriptedModel`
  is the offline stand-in.
- Handle every stop reason. "No tool calls" isn't the same as "finished". `end_turn` is an answer; `tool_use`
  runs tools; `max_tokens` means the reply was cut off, so nothing in it runs; `refusal` goes to a person;
  `pause_turn` (a long server-side tool) is sent straight back. A pause isn't one of the six turns, but more than
  three in a row stops the loop. Anything else stops the loop.
- Give the model room, then check why it stopped. Sonnet 5.5 thinks by default, and thinking counts against
  `max_tokens`. One rule for every model call in this course: an agent loop gets 16,000 tokens; a short single call
  (a check, a rewrite, a score) gets about 2,000 plus `effort: "low"`; and no call uses the text until the stop reason
  says `end_turn`. A reply cut off at 50 tokens is an empty answer, not a short one.
- Echo the assistant turn back unchanged. Each `tool_result` must reference the `tool_use` id it
  answers, and any thinking blocks must go back exactly as received.
- Check before you act. The model's tool input is validated against the schema *and* the business
  rules (the refund must equal the order total) before anything runs. A failed check goes back to the
  model as an error it can read and fix, instead of crashing the loop.
- A tool that throws is an error result too. A timeout or a carrier API that's down comes back to the model as
  "lookup_order is unavailable right now", never as the exception text, which can carry paths or secrets. The model
  tells the customer a person will follow up, and the loop keeps going.
- Irreversible actions wait for a human, and no human means no. `issue_refund` needs approval. With nobody at
  a terminal the approval refuses; only `AUTO_APPROVE=1` approves without asking, for demos. This check, and the
  argument checks above, are your first guardrail: a check in code around the model. You'll add more of them as
  the course goes on.
- Shape tools like the task. One `find_order` call beats a chain of API-shaped calls, and an error that lists
  the customer's recent orders lets the model recover where a `KeyError` doesn't. This follows Anthropic's
  [Writing effective tools for agents](https://www.anthropic.com/research/writing-tools-for-agents). With
  dozens of tools, Claude's [tool search](https://platform.claude.com/docs/en/agents-and-tools/tool-use/tool-search-tool)
  loads only the ones a request needs.
- Know what a ticket costs. Every run prints tokens and dollars. The loop resends the whole conversation each
  call, so caching the prompt prefix is the biggest lever: reads cost a twentieth of the input price on Sonnet 5.5.
  It only works above the minimum prefix (512 tokens on the 5.5 models). With the section 4 prompt our longest call is
  502 tokens, just under it; one more paragraph and caching starts paying.
- The prompt the loop sends is in `prompt.py` / `Prompt.cs`. Section 4 shows how it was written and checked.
- Know what the stand-in proves. The scripted model proves the plumbing (tools run, approvals gate,
  limits stop). It says nothing about how well a real model reasons. `--compare` puts a real one next to it, and
  evals measure it properly.

## The choices behind it

| Decision | Why |
|---|---|
| The loop is written by hand, with no framework | You can read all of it in a minute, and every later section changes one part of it |
| The loop talks to a small `create(system, history, tools)` interface, never a vendor SDK | Claude, a local model and the scripted stand-in swap without touching the loop |
| Tool input is checked against the schema and the business rule before anything runs | A prompt asks the model to be careful. A check in code is a rule |
| A failed check or a crashed tool goes back to the model as an error it can read | The model can fix the call or tell the customer. The raw exception can carry paths or secrets |
| A refund waits for a person, and nobody there means no | It can't be taken back, so the safe default is to refuse |
| The loop stops after six turns | A model that keeps asking for tools would otherwise run, and bill, without end |
| Every run prints its tokens and its cost | Cost is easier to design for from the first section than to discover later |

## When you don't need an agent

Don't build an agent when the steps are known: "where is order 2718?" is always one lookup, and a fixed workflow
answers it cheaper and the same way every time. Don't write your own loop for a big agent if a framework
already gives you approvals, tracing and retries you'd otherwise rebuild; read its loop with this one in mind.

## Try it

- Ask for a refund on an order that doesn't exist (`"Order 9999 arrived cracked"`) on the stand-in and with
  `--local`. What does each one tell the customer?
- Run `--compare` with `LOCAL_MODEL=qwen3.5:9b`. Does it call the same tools?
- In `cost.py`, set `HANDBOOK_TOKENS` to 0, then 300, and run `--cache`. Which calls start caching, and why?

## On Azure and AWS

You built this by hand so you know what it does. In a cloud account, these do the same job
(checked 2026-12-06; names change, so check the link):

| Built here | Azure | AWS |
|---|---|---|
| The tool loop, run for you | [Foundry Agent Service](https://learn.microsoft.com/en-us/azure/foundry/agents/overview) prompt agents, on the Responses API | [AgentCore harness](https://docs.aws.amazon.com/bedrock-agentcore/latest/devguide/harness.html), a managed agent loop |
| Your own loop on a hosted model | the Responses API in Microsoft Foundry | [Converse tool use](https://docs.aws.amazon.com/bedrock/latest/userguide/tool-use.html) and [prompt caching](https://docs.aws.amazon.com/bedrock/latest/userguide/prompt-caching.html) in Bedrock |

What stays yours on any cloud: checking why the model stopped, tool contracts that check before they act, and an
approval that says no when nobody answers.

Next: [section 2, workflows](../section-02-workflows/README.md).
