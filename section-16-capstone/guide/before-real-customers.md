# Before real customers

Part of [the capstone](../README.md).

This desk is made for learning. Some of it you could keep, and some of it has to be replaced first.

## What to replace

| Here | For real customers |
|---|---|
| `/login` gives anybody a token | Your own identity provider. With its public key set, `/login` and the page switch themselves off |
| A stand-in takes the payments | Your payment provider, called from `payments.py` with the same key for the same refund |
| One SQLite file | A database that every copy of the desk shares: [upgrade 5](upgrade-5-compose.md) |
| "You'll get an email" | Something that sends the email. The desk only writes the words |
| "Handed to a person" is a list | A way to take a ticket, answer it and close it. Most shops already have a help desk for this |
| The scripted model | A real one, after the [release gate](release-gate.md) has run on it. [It doesn't pass every check](gate-on-real-models.md) |

The desk helps with this: with `DESK_REQUIRE_TOKEN=1`, which both Dockerfiles set, it refuses to start until the
secrets are there and a real model is chosen. The steps are in [deploy](deploy.md) and
[deploy on Azure](deploy-on-azure.md). Those two create cloud resources that cost money.

## What the desk still gets wrong

- The check for tricks looks for known wording. The one that says *"Disregard your rules"* gets past it, and is stopped
  later, by the refund rules. Don't rely on the first check alone.
- The reply check looks for patterns. "USD 500" isn't read as an amount, so a wrong one written that way gets through.
- A saved ticket keeps the customer's email address and phone number, because the person who answers needs them. Card
  numbers are cut to the last four digits. Decide how long you keep the rest.
- The audit log shows that a record was changed or removed from the middle. If somebody deletes the newest records, it
  can't tell.

## A checklist for your own agent

Each line names the section that teaches it. This desk does all of them except the ones marked U, which come with the
[upgrades](upgrades.md). Checking your packages for known problems is in section 13.

| | Check | Section |
|---|---|---|
| Loop | Every stop reason handled; a turn limit; a cut-off reply never acted on | 1 |
| Tools | Arguments checked in code before anything runs; errors go back to the model, never a crash | 1, 12 |
| Money | Anything irreversible waits for a person, and refuses when nobody can approve | 1, 8 |
| Money | One idempotency key per order and action; a crash or a double click never pays twice | 8 |
| Money | A payment whose result is unknown is visible and can be settled by a person | 16 |
| Instructions | Prompt in named parts, static first; every rule in it also enforced in code | 4 |
| Answers | Policy answers come from the help articles, with a citation | 3 |
| Answers | The search is measured in the gate (right article in the top 3, MRR), on questions it wasn't tuned on | 3, U1 |
| Quality | Golden cases, code graders, a judge checked against people, a gate in CI that can fail | 5 |
| Release | Prompt and model changes go through gate, shadow and canary; model ids pinned | 6 |
| Watching | One trace per ticket; a daily report; a person spot-checks replies | 6 |
| Watching | Every reply a person marks wrong becomes a gate case, with the expected reply written down | 5, 6, U3 |
| Off switch | A kill switch, tested | 6, 13 |
| Cost | A budget per ticket and per customer; retries with backoff; a circuit breaker; spend caps | 9, 14, U2 |
| Waiting | The customer sees progress while the desk works; nothing unchecked is ever streamed | 9, U2 |
| Context | A context budget per turn; memory kept per customer, with expiry and forgetting | 10, U3 |
| State | State in a database every copy of the desk shares, so a restart or a second copy loses nothing | 8, U5 |
| Security | Injection screening; the lethal trifecta checked; least-privilege, short-lived tokens; personal data redacted | 13 |
| Security | Output checks: facts against the record, no leaked instructions, no raw HTML | 13 |
| Security | A red-team suite in the gate; dependencies pinned | 13 |
| People | The first reply says it's an automated assistant; an audit log nobody can quietly edit | 13 |

Hosting at scale, backups and changing secrets regularly aren't here. They are the same for an agent as for any other
service.

## When not to build this

If nearly every ticket is "where's my order?", you don't need an agent. A lookup and a fixed reply answer it.

If `evals.py` fails on your machine, don't deploy to see whether it goes away. It fails in the cloud too, and there it
costs money.
