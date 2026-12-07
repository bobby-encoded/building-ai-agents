# LangGraph (part of section 15, Python only)

LangGraph is the most widely used framework for building agents as graphs, so it's worth knowing well. This
section rebuilds Ladle & Loom's refund agent in it: the same tools, the same approval rule, the same
"crash after the refund" test as section 8.

**Python only.** LangGraph is a Python (and JavaScript) library. The C# equivalents are Microsoft Agent
Framework workflows, which you built in sections 2 and 8; the table below maps one onto the other.

| Topic | Files |
|---|---|
| LangChain vs LangGraph vs LangSmith | (talk) |
| The refund agent as a StateGraph | `refund_graph.py: build, agent, route_after_agent` |
| `interrupt()` and resume in a new process | `refund_graph.py: approval` |
| Crash, or ask twice, without a double refund | `support_desk.py: refund`, `refund_graph.py demo` |
| `create_agent` and human-in-the-loop middleware | `prebuilt_agent.py` |
| LangGraph vs MAF vs Durable Functions | the table below |

## The family

| | What it is | When you'd use it |
|---|---|---|
| **LangChain** | model and tool integrations, plus `create_agent` | a standard tool-using agent with little code |
| **LangGraph** | a graph runtime: state, nodes, edges, checkpoints, interrupts | control over the loop, approvals, long-running work |
| **LangSmith** | hosted tracing and evaluation | seeing what a run did; running evals like section 5 |

## Run it

```bash
cd section-15-frameworks/langgraph
uv run refund_graph.py demo        # start, pause, approve in a new process, crash, retry, a second ticket, history
uv run refund_graph.py start --thread t1 "Order 3141 arrived cracked. I want my money back."
uv run refund_graph.py resume --thread t1 --approve        # or --reject --note "..."
uv run refund_graph.py history --thread t1
uv run prebuilt_agent.py                                    # the same agent in a few lines
uv run tests.py
```

`prebuilt_agent.py` writes to the same ledger as the demo, so right after the demo its refund for order 3141 is
refused too: one refund per order holds across both agents. Delete `ledger.sqlite3` to watch it pay.

Offline by default: a scripted model stands in for Claude (it proves the plumbing, not the reasoning). Set
`ANTHROPIC_API_KEY` to use Claude; `LANGGRAPH_OFFLINE=1` forces offline.

## Key ideas

- **State plus reducers.** `MessagesState` holds the messages with an "append" reducer, so a node returns only
  its new messages.
- **Conditional edges route the loop.** After the agent: no tool calls → end; a refund → the approval node;
  anything else → the tool node.
- **`interrupt()` pauses the graph.** A checkpoint is saved and the process can exit. `Command(resume=...)` in
  any later process continues with the person's decision.
- **The node re-runs from the top on resume.** Anything above `interrupt()` runs twice, so nothing above it may
  have side effects. The demo prints a line there on purpose, so you can see it happen.
- **Checkpoints don't make side effects safe.** If the process dies after the refund but before the checkpoint,
  the node runs again. The idempotency key (thread id + the model's tool-call id) stops the second refund.
- **A key stops a retry, not a second ticket.** A new thread for the same order has a new key. So `refund` also
  enforces one refund per order: `order_id` is a UNIQUE column in the ledger, and the database refuses a second row
  however many people approve. The demo's step 4 shows it: thread t2 is approved, and the refund is refused.
- **The customer never sees a tool's raw string.** "Refund refused … under key t1:call_2_issue_refund" is for the
  model and the trace. The reply says it plainly: order 3141 is already refunded, $64.50, 5-7 business days. The
  system prompt asks a real model for the same, and the offline stand-in writes its replies that way.
- **`durability="sync"`** writes each step's checkpoint before the next step starts.

## The same ideas in three frameworks

| Idea | LangGraph | Microsoft Agent Framework (C#) | Durable Functions |
|---|---|---|---|
| A step | node | executor | activity |
| The flow | edges, conditional edges | edges, switch edges | orchestrator code |
| Saved progress | checkpointer (SQLite, Postgres) | checkpoint store | orchestration history |
| Wait for a person | `interrupt()` + `Command(resume=...)` | request port + response | `WaitForExternalEvent` |
| Run identity | `thread_id` | run / session id | instance id |
| Resume | re-run the node from the top | restore the snapshot | replay the orchestrator |
| Side effects | idempotency key + one refund per order (yours) | idempotency key + one refund per order (yours) | idempotency key + one refund per order (yours) |

The last row is the same everywhere: no framework makes a refund safe to repeat, or stops a second ticket from paying
again. That's always your job.

## When not to

Don't pick LangGraph for a loop that never pauses: a plain tool loop (section 1) or `create_agent` is less code to
read and debug. And if your team ships in C#, don't add a Python service only for the graph. Microsoft Agent
Framework workflows (sections 2 and 8) give you the same checkpoints and approvals in your own stack.

## Try it

These run offline. If your key is set, add `LANGGRAPH_OFFLINE=1` so they stay free.

- Start a run for an order that wasn't damaged: `uv run refund_graph.py start --thread t2 "Is order 2718 late?"`.
  The graph ends without ever reaching the approval node.
- Start a refund on a new thread, then `resume --reject --note "Photo shows no damage"`, then `history`. Find the
  checkpoint where the graph waited for you.
- Ask about an order that doesn't exist (`"Order 9999 arrived cracked"`). Which node does the run stop in?

## On Azure and AWS

You built this by hand so you know what it does. In a cloud account, these do the same job
(checked 2026-12-06; names change, so check the link):

| Built here | Azure | AWS |
|---|---|---|
| The refund graph and its checkpointer, hosted | [Foundry hosted agents](https://learn.microsoft.com/en-us/azure/foundry/agents/concepts/hosted-agents): hosting for LangGraph and Deep Agents, with a state store that can hold the checkpoints | [AgentCore Runtime](https://docs.aws.amazon.com/bedrock-agentcore/latest/devguide/agents-tools-runtime.html), which lists LangGraph |

What stays yours on any cloud: the graph, where the checkpoints live, the line that must not run twice, and the
one-refund-per-order rule.

## What changed since recording

Nothing yet.
