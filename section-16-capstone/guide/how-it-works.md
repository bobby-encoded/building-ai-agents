# How it works

Part of [the capstone](../README.md).

Here is one ticket on its way through the code. The file names are the Python ones. The C# files have the same names
with a capital letter, so `desk.py` is `Desk.cs`.

## Maya's ticket, step by step

*"Order 3141 arrived cracked. I'd like a refund."*

1. **Sign-in** (`identity.py`). The ticket arrives with a signed token that says who is asking. The desk checks the
   signature. From here on the customer is Maya because the token says so, whatever the ticket says.
2. **Limits** (`desk.py`, `runtime_layer`). Is the assistant switched on? Has Maya sent more than twenty tickets today?
3. **Message check** (`desk.py`, `input_layer`). Known tricks go to a person. Card numbers, email addresses and phone
   numbers are swapped for labels such as `[CARD_1]`, so the model never sees them. Questions that have nothing to do
   with the shop get a short, fixed answer.
4. **Agent** (`desk.py`, `route`). Plain code decides where the ticket goes. A question about the rules goes to the help
   pages. Maya's names an order, so it goes to the agent loop in `agent.py`.
5. **The tools** (`tools.py`). The model asks for `lookup_order`, then `request_refund`. Each time, the tool layer
   decides: is it Maya's order, was it looked up first, did it arrive damaged? The amount comes from the order record,
   never from the model.
6. **Reply check** (`guardrails.py`, `output_problems`). Every amount, order number and number of days in the reply has
   to come from something the desk looked up. A reply that fails is held back.
7. **Human approval** (`desk.py`, `decide`). The refund waits in the database. Sam approves it with a staff token.
8. **Payment** (`store.py`, `decide`). The desk writes down that it is about to pay, calls the provider, then writes
   down what happened. The key `refund:order:3141` goes with the payment, so the provider can recognise a repeat.

Everything above is also written to the audit log (`audit.py`). Each record is sealed together with the one before it,
which is how the page can tell that an old one was changed.

## The same thing as a drawing

```
ticket ─► who is asking? signed token, checked with the provider's PUBLIC key
       ─► runtime: kill switch, daily cap per customer per day
       ─► input: injection screen, redact card / email / phone, on-topic check
       ─► router ─┬─► help articles: search, grade, cited answer ─► skills ─► a person
                  └─► agent loop: the model ◄─► tool layer (own orders only, refund rules, approval,
                                                 one refund per order, time limits, step budget, cost ceiling)
       ─► output: facts check, no raw tool output, no markup or canary ─► held? one more try on the bigger model
       ─► cost and reply time from usage and the clock ─► SQLite: the run, the conversation, the audit chain
       ─► one trace: invoke_agent ─┬─ guardrail spans ─ chat spans ─ execute_tool spans
                                   └─ later, in the same trace: approve_refund ─ payment refund
```

## Which section each part comes from

| Part | File | Lesson |
|---|---|---|
| The agent loop: every stop reason handled, tool results in one message, a step budget | `agent.py` | 1, 12 |
| Model adapters for Claude and Ollama, one interface, errors turned into a hand-off | `models.py` | 1, 12 |
| Tools with checked arguments, a time limit, and failures that never crash the run | `tools.py` | 1, 12 |
| The customer comes from a signed, scoped, short-lived token | `identity.py` | 13 |
| Approval by a person, never your own, and the autonomy level from the agent's record; a person settles a payment the provider never confirmed | `desk.py` (`decide`, `settle`), `data/agent.json`, `data/staff.json` | 1, 8 |
| Durable state: runs, conversations (each reply saved with the desk's record of what the tools did), approvals, refunds, counters | `store.py`, `desk.py` (`desk_note`) | 8, 10 |
| One refund per order, whichever ticket asks; an idempotency key per order and action; the payment call outside the transaction | `store.py` (`decide`) | 8, 14 |
| Help articles: BM25, the grade, a cited answer | `knowledge.py` | 3 |
| Skills loaded only when needed | `knowledge.py`, `data/skills/` | 10 |
| A router in front, in code | `desk.py` (`route`) | 2 |
| Four guardrail layers: runtime, input, tool, output | `guardrails.py`, `tools.py`, `desk.py` | 13 |
| The on-topic check with embeddings | `ontopic.py` (copied from section 13 as it is) | 13 |
| Injection screen on tickets and on articles; personal data redacted | `guardrails.py`, `knowledge.py` | 9, 13 |
| The facts check: amounts, order numbers, "refunded", policy numbers | `guardrails.py` (`output_problems`) | 13 |
| One OpenTelemetry trace per ticket, GenAI span names and attributes | `telemetry.py` | 6, 12 |
| Cheap model first, the bigger one when a check fails | `desk.py` (`from_agent`) | 9 |
| Cost from each response's `usage`, priced from `data/prices.json` | `models.py`, `desk.py` | 1, 9 |
| A keyed hash chain over the audit log | `audit.py` | 13 |
| Code graders on outcomes and tool calls, a calibrated judge | `graders.py`, `judge.py` | 5 |
| Simulated customers and a release gate with a budget; variants that break it | `evals.py`, `variants.py` | 5, 6, and this section |
| The red-team suite, against the whole desk | `evals.py`, `data/attacks.json` | 13 |
| The overnight queue that survives a crash | `backlog.py` | 14 |
| Only the tool layer holds the payment key | `payments.py` | this section |

## What was decided, and why

| Decision | Why |
|---|---|
| The capstone is one project with no imports from other sections | It can be copied, built and deployed by itself |
| It runs on a scripted model by default, with a local model and Claude as options | The default run is free and repeatable, and the numbers to trust come from a real model |
| The budget is written down first, and the release gate checks it | Cost and reply time are design inputs. A desk that answers well and too slowly still fails |
| The gate grades behaviour: status, which tools ran, whether money moved | Wording changes from one model and one run to the next |
| A double refund is stopped in two layers | The idempotency key stops a retry, and one refund per order stops a second ticket |
| Facts in a reply are checked against data before it goes out | A fluent reply can quote an amount or a policy that isn't on record |
| Only the tool layer reads the refund key, and a test checks it | The loop and the model should hold nothing worth stealing |
| The caller is identified by a signed token checked with the provider's public key | The desk never has to hold a secret that could mint tokens |
| The deploy creates no log workspace and is deleted as one resource group | Log ingestion is the bill people forget |
| A failing gate blocks the deploy | If it fails on your machine it fails in the cloud too, only more expensively |

## Read more

- [The release gate](release-gate.md): how the desk is graded before a release, and
  [what happened on real models](gate-on-real-models.md).
- [Where each part runs](where-each-part-runs.md): why only one file may read the payment key.
- [A ten-minute walkthrough](walkthrough.md): the desk as a demo for your team.
- [Day one and every day after](day-one-and-after.md): what to watch once customers are using it.

Next: [change it](change-it.md).
