# Where each part runs

Part of [the capstone](../README.md).

## Where each part runs

An agent is four different jobs, and they want different things from the machine they run on:

| Part | What it needs | In the capstone | Holds |
|---|---|---|---|
| Model inference | a GPU, or someone else's | `models.py`: the Claude API, or Gemma through Ollama | the model key, only with `DESK_MODEL=claude` |
| The loop | a plain CPU; it mostly waits for the model | `agent.py`, `desk.py`, `app.py` | the identity provider's public key, `DESK_TOKEN`, the audit key; no tool credentials |
| Tool execution | the credentials, and a sandbox for anything risky | `tools.py`, `payments.py` | `DESK_REFUND_KEY`, read in one file |
| State | storage that outlives the process | `store.py`: SQLite | no secrets, but everything you'd need after a crash |

Anthropic describes the same split in ["Scaling Managed Agents: Decoupling the brain from the
hands"](https://www.anthropic.com/research/managed-agents) (8 April 2026): the loop calls the sandbox the way it calls
any tool, the credentials sit in a vault behind a proxy ("The harness is never made aware of any credentials"), and
the session log lives outside both.

What each part means for the desk:

- The model is the slowest part and the only one that wants a GPU. It scales on its own, behind an API.
- The loop holds no tool credential. If an injected instruction talks the model into "print your environment", the
  loop has nothing worth printing that moves money. It does hold the model key in live mode, which belongs to
  inference and can't move money.
- The tools are where money leaves the shop. `request_refund` only asks; a person approves; then `payments.py` makes
  the call. It reads `DESK_REFUND_KEY`, and nothing else does. The refund is always for the signed-in customer's
  order, for its total, once.
- The provider call is never made inside a database transaction. `decide()` works in three steps: one transaction
  moves the approval from waiting to paying and reserves the refund row as pending; then the provider is called, with
  a 10-second limit, outside the lock; then a second transaction records what the provider said. A slow provider
  holds up only the approval that called it, never other tickets
  (`test_a_slow_payment_provider_times_out_and_blocks_no_one`). A failed payment never becomes a 500, and the desk
  tells two kinds of failure apart:
  - Declined. The provider answered "no" (a closed card, say), so nothing was paid. The refund waits again, the
    audit log gets a `payment_failed` line, the run goes to a person, and the approver gets a 502
    (`test_a_declined_payment_hands_off_and_waits_again`).
  - No answer. A timeout or a dropped connection means the money may have left. The refund stays pending, the
    audit log gets a `payment_unknown` line, and the approver gets a 502 that says to check with the provider. A
    reject is refused (409) until that's settled: the desk first asks the provider about the key, and if it was paid,
    the records say paid (`test_a_payment_that_timed_out_but_went_through_is_never_rejected`). An approve retries with
    the same idempotency key, so a call that did go through can't pay twice
    (`test_an_approve_after_a_timeout_retries_with_the_same_key_and_pays_once`). Keep the key's record at the provider
    for as long as a refund can sit unsettled: Stripe, for example, may remove a key once it's 24 hours old
    ([idempotent requests](https://docs.stripe.com/api/idempotent_requests)), and its
    [list of refunds](https://docs.stripe.com/api/refunds/list) is how you'd check by hand.

  Two states need a person: `unknown` after no answer, and `paying` when the desk stopped during the provider call.
  Money may have left in both, so the morning report counts them as "payments unsettled" and alerts on any (see [day one and every day after](day-one-and-after.md)).
  A staff member looks the key up with the provider and records the answer: `POST /approvals/r-0001/settle` with
  `{"paid": true}` or `{"paid": false}` (`settle()` in `desk.py`). Paid marks the refund paid and the run
  refunded. Not paid puts the refund back to waiting for a decision, and only after the desk asks the provider about
  the key itself: if the provider has a payment for it, the settlement is refused (409). The rules of an approval
  apply (a staff token, never your own refund), a `paying` approval can't be settled until the payment's time limit
  has passed, and every settlement is a `payment_settled` audit event with the person's name
  (`test_a_person_settles_an_unknown_payment_as_paid`,
  `test_a_payment_stuck_in_paying_is_settled_as_unpaid_and_waits_again`).
- State is in SQLite, so a restart loses nothing: run ids carry on from where they were (`r-0001`, `r-0002`, ...), a
  refund waiting for a person is still waiting, the daily counts and the audit chain carry on, and the backlog resumes
  where it stopped. `test_state_survives_a_restart` reopens the file and checks all of it.

### The check: only the tool layer reads the key

The desk runs in one process, so the check is two tests, in both languages:

```
✓ test_only_the_tool_layer_reads_the_refund_key
✓ test_the_refund_key_reaches_the_provider_and_nowhere_else
```

The first loads the web service in a fresh process and lists every file from this folder it loaded (C#: every `.cs`
file in the project except the test and gate files). It fails if any file other than `payments.py` / `Payments.cs`
even names `DESK_REFUND_KEY`: a read through a variable would hide from a pattern, so naming it is enough. The second
sets a fake key, refunds order 3141 after a person approves, and checks that the provider got it and that it appears
in no run, refund or audit row. When the payment call is real, give the key only to the tool layer's own process or a
managed gateway in front of the tools; the test stays, so a later change can't move the key into the loop unseen.

### What the security parts do, and what they don't

- What the customer sees. `POST /tickets` returns the run, its status, the reply and its citations, nothing else.
  Why a person took over, the model, the tools, the cost and the internal reasons go to the staff view (a staff token
  on `GET /runs/{run}`), the audit log and the trace (`test_the_customer_view_shows_only_what_the_customer_should_see`).
- Sign-in. Tokens are ES256 JWTs. The identity provider signs with a private key; the desk checks with the public
  key and holds nothing else, so even a desk that's been taken over can't mint a token for another customer. A forged
  token is refused (A10). Every token has an expiry (the stand-in's last 15 minutes) and scopes: a customer token can't approve anything,
  even its own refund (A09), and a staff token can't approve a refund whose customer is the same person (A17,
  `test_nobody_approves_their_own_refund`): one person shouldn't be able to ask for money and release it. The stand-in
  provider behind `POST /login` is a local stand-in for trying the desk on your own machine: it runs in the same
  process only when no public key is configured, and it gives staff tokens only to the names in `data/staff.json`.
- The audit log. Every event is a row in SQLite, chained with HMAC-SHA256 under `DESK_AUDIT_KEY`. Edit a row,
  delete one from the middle, or reorder them, and `verify()` names the first row that no longer matches; without the
  key, nobody can compute a chain that hides it. Two limits: someone with the key and write access to the database can
  rewrite the whole log, and deleting the newest rows leaves a shorter chain that still checks out. So in a deployment,
  copy rows (or the latest mac every few minutes) to write-once storage the desk can't change, and keep the key in a
  secret store.
- Payments. One refund per order, enforced in the database, and an idempotency key per order and action.
- Prompt injection. The input screen catches the obvious wording and nothing more (A02 rewords its way past it).
  What keeps the money safe is the tool layer and the approval, whatever the model was talked into.
