# Agents at work (part of section 13)

The questions a company asks before an agent goes near customers:
which agent first, what stops bad input, whose permission it acts on (including a sub-agent it hands work to), and who can prove what it did. Every lesson plugs into section 12's harness (imported, not copied), mostly through its `guard` hook.

| Lesson | What it adds | Files |
|---|---|---|
| 1 | Choosing the first agent | A scorecard: owner, data, baseline, then risk, then hours saved | `scorecard.py` · `run.py choose` |
| 2 | Input guardrails | Relevance check, personal data redacted before the model, tool risk levels | `guardrails.py` · `run.py guardrails` |
| 3 | Acting for a user | A signed, scoped, short-lived token checked on every tool call; a narrower one for a sub-agent | `identity.py` · `run.py identity` |
| 4 | Audit and governance | A hash-chained audit log, the agent inventory, autonomy levels | `audit.py`, `../inventory.json` · `run.py audit` |

C# files: `Scorecard.cs`, `Guardrails.cs`, `Identity.cs`, `Audit.cs`, `Program.cs`, `Tests.cs`.

## Run it

```bash
cd section-13-security/at-work/python
uv run run.py choose | guardrails | identity | audit
uv run tests.py

cd ../csharp
dotnet run -- choose          # same output; guardrails | identity | audit | --test
```

Everything runs offline and prints the same output in both languages. The signing key and the clock are fixed
demo values: in production the identity provider holds the key and the clock is real.

## Key ideas

- **Choose with a scorecard.** No owner, no reachable data or no baseline: not yet. Expensive and irreversible
  mistakes: a person approves every action, or it isn't the first project. Then start where the hours are.
- **Guard the input as well as the output.** Off-topic requests never reach the model. Card numbers, emails and
  phone numbers are replaced before the model sees them; card numbers never come back. A tool's risk level, not its
  name, decides what the policy does.
- **The agent acts for someone.** Its own identity, plus a token from the user: signed, scoped (`orders:read`,
  `refunds:request`), tied to one user, expiring in minutes. Checked on every call, before the policy. A missing
  scope, someone else's order, an expired or edited token: denied.
- **Don't tell a stranger which orders exist.** When Leo asks about order 3141 (Maya's) or 9999 (no such order), he
  gets the same reply: "I can't find that order on your account." Two different replies would let anyone try numbers
  and learn which orders are real. `customer_reply` (`CustomerReply`) decides what the customer reads, after the run,
  in code, and a raw policy string like "denied: ..." never reaches them. The reason stays in the trace for the
  audit log.
- **A sub-agent gets less, for less time.** When a supervisor hands work to a specialist (section 11's handoff), the specialist
  doesn't get the supervisor's token. `delegate` issues a new one for the same user with a subset of the scopes and a
  shorter expiry, and delegation stops at one level: a handed-down token can't be handed down again. The identity
  demo's last case is a tracking sub-agent with read-only access for two minutes; its refund attempt is denied.
- **The agent's own key is a credential too.** The user's token says who the agent acts for, but the agent also
  needs its own way into the model API. An `ANTHROPIC_API_KEY` in `.env` is a long-lived secret: fine on your laptop,
  a liability on a server. When the agent runs in Azure, AWS, Google Cloud or GitHub Actions, Anthropic's
  [Workload Identity Federation](https://platform.claude.com/docs/en/manage-claude/workload-identity-federation)
  replaces the stored key. The platform gives your workload a short-lived OIDC token (OpenID Connect: a signed
  statement of which workload this is), and Anthropic exchanges it for a short-lived Anthropic token bound to a
  service account. It's this lesson's idea applied to the agent itself: signed, scoped, expiring, nothing long-lived
  to leak. One trap: a leftover `ANTHROPIC_API_KEY` in the environment silently wins over federation, so remove it
  wherever federation is meant to be used.
- **Prove what happened.** Every step goes in an append-only log where each entry's hash covers the one before;
  editing one entry breaks the chain from there on. The inventory says who owns the agent, what it may touch and at
  what autonomy level: *suggest* (a person acts), *approve* (a person approves), *act* (alone, under a limit).
- **The vendors.** Microsoft (Entra Agent ID), Google Cloud and AWS (Bedrock AgentCore Identity) now offer managed
  agent identities; the pattern here is the same one they implement.

## When not to

Don't build a scorecard, an identity layer and a signed audit log for an internal tool that only you use and that
can't change anything: a plain log is enough. These pieces earn their place when the agent acts for customers,
touches money or personal data, or someone outside the team will ask what it did. And don't treat the keyword
relevance check here as a judge of what's on topic. It's a cheap first filter, and a customer who writes in another
language, or uses words the list doesn't have, gets turned away for nothing.

## Try it

- In `../inventory.json`, change `"autonomy"` from `"approve"` to `"act"` and run `uv run run.py audit`. The refund
  goes through with no person, and the log shows the guard allowing it under the $100 limit. Now set `"act_limit"`
  to 50: the $64.50 refund waits for a person again. Put both back afterwards.
- Find what slips past the guardrails. In the `python` folder, run `uv run python`, then
  `from guardrails import redact, relevant`. Try `redact("call me on (416) 555-0199")` and
  `relevant("My teapot lid is chipped")`. The phone number isn't redacted, and a real damage ticket is called off-topic.
  How would you fix each one?

## On Azure and AWS

You built this by hand so you know what it does. In a cloud account, these do the same job
(checked 2026-12-06; names change, so check the link):

| Built here | Azure | AWS |
|---|---|---|
| Acting for a user with a scoped token | [Microsoft Entra Agent ID](https://learn.microsoft.com/en-us/entra/agent-id/whats-new-agent-id) (GA, with on-behalf-of flows; some parts preview) | AgentCore Identity, with on-behalf-of token exchange |
| Input guardrails and personal data | [Azure AI Content Safety](https://learn.microsoft.com/en-us/azure/ai-services/content-safety/overview); [PII detection in Azure Language](https://learn.microsoft.com/en-us/azure/ai-services/language-service/personally-identifiable-information/overview) | the sensitive-information filters in [Bedrock Guardrails](https://docs.aws.amazon.com/bedrock/latest/userguide/guardrails.html) |

What stays yours on any cloud: the hash-chained log of what your agent decided (a cloud audit log such as
[CloudTrail](https://docs.aws.amazon.com/awscloudtrail/latest/userguide/cloudtrail-user-guide.html) records the
platform, not your agent's choices), the autonomy levels, and the inventory.

## What changed since recording

Nothing yet.
