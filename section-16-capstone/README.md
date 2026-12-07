# 16 · Capstone: the support desk

Read with: [Capstone](https://bobbyencoded.com/blog/2026/12/06/building-ai-agents-16-capstone)

Each section solved one problem. Here the solutions work together in one support desk that you can run, watch, break
and change.

A customer writes in: *"Order 3141 arrived cracked. I'd like a refund."* An agent looks the order up and asks for the
refund. The rest of this folder decides whether that refund is allowed: who is asking, whose order it is, what a person
at the shop says, and what happens when the payment provider doesn't answer.

![The support desk page: Maya's refund has passed five checks and is waiting for Sam](guide/images/desk.png)

It is written twice, in **Python** and in **C#**, and both behave the same. Pick one.

## Start the desk

It runs on your own machine. There is no account to make, no key to get and nothing to pay.

**Python.** You need [uv](https://docs.astral.sh/uv/).

```bash
cd section-16-capstone/python
uv run uvicorn app:app --port 8000
```

Then open **http://localhost:8000**.

**C#.** You need the .NET 11 SDK.

```bash
cd section-16-capstone/csharp
dotnet run
```

Then open **http://localhost:5000**.

## Your first ticket

The row at the top of the page shows what each part did with the ticket. A part turns green when it lets the ticket
pass and red when it stops something. The desk itself takes a fraction of a second, so the page plays it back slowly.

1. Leave the form as it is, *A cracked pour-over set*, and press **Send**. The ticket stops at **Human approval**. The
   agent can only ask for a refund.
2. Click the ticket. It opens into the steps behind the answer: what the model asked for, and what the desk allowed.
3. Press **Approve as Maya**. The desk refuses, because a customer can't approve a refund.
4. Now press **Approve**, as Sam, who works at the shop. The $64.50 appears under **Refunds paid**.
5. Send the same ticket again. Maya is told the order was already refunded, and nothing more is paid.

The model is scripted by default: fixed rules that play the part of a language model, mistakes included. That keeps
every exercise free and the same for everyone. [You can switch to a real one](guide/commands.md#use-a-real-model).

## Where to go next

| | What you do | Time |
|---|---|---|
| 1. [Break it](guide/break-it.md) | Trick the agent, lose a payment, restart the desk halfway. Guess first, then watch. | about 40 minutes |
| 2. [How it works](guide/how-it-works.md) | Follow one ticket through the code, with the section behind each part. | about 30 minutes |
| 3. [Change it](guide/change-it.md) | Teach it a new answer, let it pay small refunds alone, and see the release gate object. | about an hour |
| 4. [Before real customers](guide/before-real-customers.md) | What this desk leaves out, and a checklist for your own agent. | 15 minutes |
| 5. [Go further](guide/upgrades.md) | Five upgrades you write yourself, each with tests that fail until yours works. | an evening each |

## Stop the desk

Press Ctrl+C in the terminal. The tickets and refunds stay in one file, `desk.sqlite3`, and are there on the next
start. To begin with an empty desk, stop it and delete that file.

## What is in this folder

| Folder or file | What it holds |
|---|---|
| `python`, `csharp` | The desk, once in each language, with the same file names |
| `page` | The page, shared by both. It only exists on your own machine: a deployed desk doesn't serve it |
| `data` | Orders, help articles, prices, the budget, and the cases the release gate runs |
| `guide` | The pages above, and [every command](guide/commands.md) |
| [`discovery-brief.md`](discovery-brief.md), [`trade-off-memo.md`](trade-off-memo.md) | The brief the desk was built from, and one page on what was chosen and why |
| [`REVIEWER.md`](REVIEWER.md) | The design, its limits and the test results on one page, for somebody reviewing the code |

The folder needs nothing from the rest of the course. Copy it anywhere and it still runs.

## If something doesn't start

- **The port is in use.** Something else is on 8000 or 5000, perhaps another copy of the desk. For Python, change the
  number after `--port`. For C#, use `dotnet run --urls http://localhost:5001`.
- **The page says the desk is not answering.** Look in the terminal where you started it. If it stopped, start it again.
- **Order 3141 is already refunded.** You approved it on an earlier run. Start with an empty desk, as above.
