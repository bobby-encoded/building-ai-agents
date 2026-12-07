# 15 · Frameworks

Read with: [Frameworks](https://bobbyencoded.com/blog/2026/12/06/building-ai-agents-15-frameworks)

## What a framework does for you

An agent framework runs the loop for you and adds pausing for a person, saved progress, sub-agents and tracing. That
helps, and it puts a layer between you and the model. Anthropic's advice is to start with the API directly and
understand what any framework does underneath.

## Where do the rules end up?

The shop's hand-written loop works, then people ask for sub-agents, tracing and built-in approvals. The risk is where
the rules end up. This section runs the same tools in the Claude Agent SDK, the OpenAI Agents SDK, Microsoft Agent
Framework and LangGraph, with the rules kept in the tools, not in any one framework.

## The same tools in each framework

You built the agent loop by hand in section 1, and a harness around it in section 12. Frameworks give you both
as a library and add their own features. Before the capstone assembles the desk from your own code, this
section plugs **the same Ladle & Loom tools and rules** into three of them, so you can compare like for like:

| Framework | What it shows | Files |
|---|---|---|
| Claude Agent SDK | the Claude Code harness as a library: in-process MCP tools, a sub-agent, a permission callback | `python/claude_agent.py` |
| OpenAI Agents SDK | the same agent swapped in, with `needs_approval` pausing the run | `python/openai_agent.py` |
| Microsoft Agent Framework (C#) | `ChatClientAgent` with `ApprovalRequiredAIFunction` | `csharp/Program.cs` |
| LangGraph (Python) | the refund agent as a graph: interrupt, resume, crash recovery | `langgraph/` |
| Choosing a framework | criteria, not fashion | the table below |

The tools and rules are written once: `python/shop_tools.py` and `csharp/Shop.cs`. No framework gets to decide
whether a refund is allowed.

`langgraph/` (Python only) builds the refund agent as a graph: interrupt and resume, crash recovery and the prebuilt
agent. It has its own [README](langgraph/README.md) and tests.

## Run it

```bash
cd section-15-frameworks/python
uv run openai_agent.py            # offline: a stand-in Model plugged into the SDK
uv run openai_agent.py --reject
uv run claude_agent.py --check    # builds the Claude Agent SDK options without calling a model
uv run claude_agent.py            # live: needs Claude Code signed in, or ANTHROPIC_API_KEY
uv run tests.py

cd ../csharp
dotnet run                        # offline: a stand-in IChatClient
dotnet run -- --reject
dotnet run -- --test
```

The OpenAI Agents SDK and Microsoft Agent Framework both let you plug in your own model, so they run offline here
and print the same transcript. The Claude Agent SDK always drives a real model (it runs Claude Code underneath), so
it has no offline mode; its tests check the wiring instead. It has no C# library, so those two wiring tests are
Python only: `uv run tests.py` runs 7 tests and `dotnet run -- --test` runs 5, and the other five match one for one
(the shared rules, approve, reject, only the refund pauses, and an answer that's never a tool's raw string).

Underneath, the Claude Agent SDK starts the Claude Code CLI, and the CLI reads the machine's own Claude Code setup
unless you tell it not to. `claude_agent.py` sets `strict_mcp_config=True` and `setting_sources=[]`, so the agent sees
only the shop's MCP server and none of your settings, skills or CLAUDE.md files. A live run, 2026-12-06, on
`claude-haiku-5-5` shows why: on a machine with many MCP servers set up, each model call for the same ticket carried
up to 540,000 tokens of tool definitions and settings without those two lines, and about 1,400 with them. Both runs
refunded order 3141 once, after the approval callback said yes. In that run the main agent called the refund tool
itself rather than handing the ticket to the `refunds` sub-agent, so the sub-agent is an option the model may or may
not take.

## What each one adds over the hand-written loop

| | Claude Agent SDK | OpenAI Agents SDK | Microsoft Agent Framework |
|---|---|---|---|
| Languages | Python, TypeScript | Python, TypeScript | C#, Python |
| Your tools | `@tool` + an in-process MCP server | `@function_tool` | `AIFunctionFactory.Create` |
| A person approves | `can_use_tool` callback | `needs_approval=True` → `result.interruptions` → `state.approve` | `ApprovalRequiredAIFunction` → approval request → response |
| Sub-agents | `agents={...}` (`AgentDefinition`) | handoffs, agents as tools | workflows (section 2), agents as tools |
| Built in | files, shell, web, skills, sessions, context management | tracing, guardrails, sessions | workflows, checkpoints (section 8), any `IChatClient` |
| Models | Claude | OpenAI by default; others through adapters | any provider with an `IChatClient` |

## Choosing a framework

Ask these, in this order:

1. **Do you need one at all?** A workflow (section 2) or the 40-line loop (section 1) is often enough.
2. **Which language does the team ship in?** A framework your team can't debug is a liability.
3. **What must it do that's hard to build?** Durable waits and checkpoints → [the table in `langgraph/`](langgraph/README.md), which
   already maps LangGraph, MAF and Durable Functions onto each other. A coding or file-working agent with sub-agents and
   skills → the Claude Agent SDK. Simple tool agents with tracing → the OpenAI Agents SDK.
4. **Which models must it support?** Check before you commit, not after.
5. **Can you leave?** Keep your tools and rules in your own code (as here), so a framework is a thin layer you can
   swap.

[`langgraph/`](langgraph/README.md) compares three frameworks on waiting for a person and resuming. Here are the two
this section adds, on the rows that matter for the refund:

| Idea (the same rows as `langgraph/`) | Claude Agent SDK | OpenAI Agents SDK |
|---|---|---|
| Wait for a person | `can_use_tool` callback, answered in the same process | `needs_approval=True` → `result.interruptions` |
| Resume | the callback returns and the run carries on | `state.approve` / `state.reject`, then `Runner.run(agent, state)` |
| Side effects | idempotency key + one refund per order (yours) | idempotency key + one refund per order (yours) |

The last row is the last row of that table again. Neither SDK makes a refund safe to repeat.

## What stays out of the framework

| Decision | Why |
|---|---|
| Write the loop by hand once before picking a framework | Otherwise you won't know what the framework is doing for you |
| First ask whether you need one at all | A workflow or the hand-written loop is often enough |
| Choose by what is hard to build yourself: durable waits, sub-agents and skills, or tracing | Each framework is strong at a different one |
| Check which models it supports before you commit | Finding out afterwards means a rewrite |
| Tools and business rules stay in your own code | The framework stays a thin layer you can swap |
| The refund stays safe through your own idempotency key and one refund per order | No framework here makes a refund safe to repeat |

## When to wait with a framework

Don't pick a framework before you've written the loop once (section 1), or you won't know what it's doing for you.
Don't bring one in for a single tool call or a fixed sequence of steps: a workflow (section 2) is less code. And don't
let a framework hold your business rules. If the refund rules live in a framework callback, changing frameworks means
rewriting them.

## Try it

- Run `uv run openai_agent.py` and `dotnet run`. Two frameworks, the same tool calls and the same answer.
- Change `TICKET` in `openai_agent.py` (`Ticket` in `Program.cs`) to `"Order 2718 arrived cracked, refund please."`
  and run it. The person approves, and the refund is still refused. Which file said no, and what happens to that
  rule if you swap frameworks?
- Run `uv run claude_agent.py --check`. Which tools can the `refunds` sub-agent use, and which can't it?

## On Azure and AWS

You built this by hand so you know what it does. In a cloud account, these do the same job
(checked 2026-12-06; names change, so check the link):

| Built here | Azure | AWS |
|---|---|---|
| The same agent in a framework | [Foundry hosted agents](https://learn.microsoft.com/en-us/azure/foundry/agents/overview) take Agent Framework, LangGraph, the OpenAI Agents SDK and the Claude Agent SDK | [AgentCore Runtime](https://docs.aws.amazon.com/bedrock-agentcore/latest/devguide/using-any-agent-framework.html) takes any framework, including [Strands Agents](https://strandsagents.com/) and the OpenAI Agents SDK |

What stays yours on any cloud: the business rules in your tools, and the evals that compare one framework with
another.

Next: [section 16, capstone](../section-16-capstone/README.md).
