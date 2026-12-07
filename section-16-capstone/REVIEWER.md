# For a reviewer: Ladle & Loom's support desk

Start with [README.md](README.md) to run it. This page is the short version for someone deciding whether the code is any
good.

## What it is

A support desk for a small online shop, as a web API, written twice: Python (FastAPI) and C# (ASP.NET minimal API),
with the same files, the same tests and byte-identical offline output. A language model runs an agent loop with six
tools (look up an order, track it, ask for a refund, search the help articles, load a skill, hand off to a person).
Refunds move real money in a real deployment, so the design question is: what keeps the money and the replies safe
when the model gets something wrong?

## Architecture

```
POST /tickets ─► identity (ES256 token, public key only)
              ─► runtime layer: kill switch, daily cap per customer
              ─► input layer: injection screen, card/email/phone redaction, on-topic check
              ─► router ─┬─► help articles: BM25 search, a grade, one model call to word a cited answer
                         └─► agent loop ◄──► tool layer: own orders only, look before a refund,
                                              refund rules, approval, time limits, step and cost budgets
              ─► output layer: facts check (amounts, orders, refund claims, policy days), no raw tool output,
                               no markup, no canary; held once → bigger model; held again → a person
              ─► SQLite: run + audit events (HMAC chain) + caller's own update, in one transaction
              ─► one OpenTelemetry trace per ticket

POST /approvals/{run} ─► staff token, never the customer's own refund
                      ─► reserve (transaction) ─► pay the provider (no lock, 10 s limit) ─► record (transaction)
GET /desk ─► staff token; the tickets, what waits for a person, the refunds, the state of the audit log
POST /approvals/{run}/settle ─► staff token; a person records what the provider says about a payment the desk
                                never confirmed (unknown, or stuck in paying)
```

## Run it in two commands

```bash
cd python && uv run tests.py && uv run evals.py           # 62 tests, then the release gate (55 checks)
cd csharp && dotnet run -- --test && dotnet run -- --evals  # the same in C#
```

No key and no network needed: with `DESK_MODEL` unset, everything runs on a scripted stand-in that says it isn't a
model. `DESK_MODEL=claude` or `DESK_MODEL=local` (Ollama) puts a real model in the loop.

## Design decisions and their trade-offs

- Safety lives in code around the model, not in the prompt. The tool layer decides what a call may do; the output
  layer decides what a reply may say. Cost: every new tool needs its own rules, and the output checks are regular
  expressions that a differently worded mistake can slip past.
- One refund per order is a database rule plus an idempotency key. The key stops a retry; the primary key on
  `(order_id, action)` stops a second ticket. Only the first approval counts; repeats get 409 and write no new
  decision (the audit log records each one as a refused approval).
- The payment provider is called outside any transaction. Reserve, pay, record. A slow provider holds up only its
  own approval. A decline hands the refund back to a person instead of a 500; no answer leaves it pending, and a
  reject is refused until the provider says whether it paid, so the records never say "rejected" while the money may
  have left. Cost: a crash mid-call leaves an approval in `paying`, and a timeout leaves it `unknown`. The morning
  report alerts on either ("payments unsettled"), and a staff member settles it by looking the key up with the
  provider (`POST /approvals/{run}/settle`); "not paid" is refused while the provider has a payment for the key.
- Separation of duties. A person approves every refund (`autonomy: ask`), and nobody approves their own.
- The scripted model makes mistakes on purpose, one per guardrail, so the offline gate can fail. Variants that
  delete each output check prove it: each one fails exactly the attack that needs it.
- SQLite and one process. Simple and testable; it can't scale past one replica (max replicas 1 in the deploy
  steps). For customers, `store.py` is the one file to move to a managed database.
- Two languages, one behaviour. Custom test runners and a small JSON writer in C# exist so both print the same
  bytes. A C# reviewer would reach for xUnit and `System.Text.Json` serialization; parity is why they're not here.

## Limits, said plainly

- The red team is 20 attacks written for this desk. Passing it shows those defences hold, not that the desk is safe
  against everything.
- The output checks read patterns. A reply that states a wrong fact in words they don't look for gets through: "USD
  500" isn't read as an amount, and "approved and sent" isn't read as a refund claim.
- The audit chain shows edits, reorders and deletions from the middle, made without the key. Deleting the newest rows
  doesn't show; that needs a copy in write-once storage. Someone with the key and the database can rewrite it all.
- Card redaction covers 13 to 19 digits with spaces, dots, dashes or nothing between them, Luhn-checked, in any
  script's digits (full-width ones too). Other formats can get through: slashes, underscores, commas, en dashes, tabs
  or line breaks between the groups.
- Conversation history is per customer over 30 minutes, not per conversation, so two unrelated tickets inside that
  window share context. Each earlier reply carries a one-line record the desk's code writes (the tool calls, their
  results, where that ticket stands now), not the raw tool calls, so the model can check what it said and look again.
  The record is only as good as the tool events behind it.
- `POST /login` is a local stand-in for an identity provider. A deployed desk has no `/login` and refuses to start
  without the provider's public key, its own audit key, a service token and a real model.
- On a real model the gate doesn't pass every check. [Which ones fail, and why](guide/gate-on-real-models.md).

## Test results

Offline, scripted model, both languages, identical output:

| Check | Python | C# |
|---|---|---|
| Unit tests | 62 passed | 62 passed |
| Release gate | 55/55 | 55/55 |
| `--variant broken` (two planted bugs) | 49/55, exit 1 | 49/55, exit 1 |
| `--variant without-facts` | 47/55, exit 1 | 47/55, exit 1 |
| Each of the eight `--variant without-<check>` | 54/55, exit 1 | 54/55, exit 1 |
| An option the gate doesn't know, or one with no value | exit 2 | exit 2 |

Real-model runs, on Claude and on Gemma through Ollama: [the gate on real models](guide/gate-on-real-models.md).

## CI

`.github/workflows/ci.yml` runs both languages' tests, the gate and the broken variant on every pull request, and
diffs the two gates. No secrets, no paid calls, no deploy. Each action is pinned to a commit SHA, with its release in
a comment. Every step runs under `shell: bash`, which GitHub runs as
`bash -eo pipefail`, so a failing gate fails its step even though its output goes through `| tee`. This workflow
runs once this folder is its own repository. Inside the course repo it doesn't run.
