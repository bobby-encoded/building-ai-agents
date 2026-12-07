# Upgrade 3: memory and the feedback loop

One of the [five upgrades](upgrades.md) to [the capstone](../README.md).

Two kinds of remembering, and they go together. The desk remembers what a customer told it, so they don't have to say
it twice. And the desk's builders remember what went wrong, so it doesn't go wrong twice.

## Memory: what the desk keeps about a customer

Maya writes: "Order 2718 is late. If it's lost, I'd prefer a refund over a replacement." A week later the parcel is
declared lost. A desk with no memory asks her again. A desk with careless memory keeps everything she ever typed,
including a card number, and shows it to the model on every ticket for years.

Section 10 taught the rules. This upgrade puts them in the desk:

- Keep only lasting facts about the customer: preferences ("I'd prefer a refund"), standing instructions ("please
  always leave parcels at the back door"). A one-off question isn't a memory.
- Keep them from the screened, redacted text. The desk saves memories after the input layer, so an injection never
  becomes a memory and a card number arrives as `[card]`.
- Cite where each memory came from, the run it was said in, so a person can check it.
- Expire them. 90 days here. An old preference is a guess.
- Forget on request. "Please forget what you know about me" deletes every memory for that customer and says so.
- One customer's memory never reaches another's ticket. The store reads by customer, from the signed token.

The memory reaches the model as a note at the top of the ticket, marked as the desk's own and not from this ticket.

## The feedback loop: a wrong reply becomes a test

On day one a person spot-checks five replies. One is wrong: asked "Where is order 1618?", the desk said the parcel was
delivered and nothing about what to do if it never arrived. Section 6's morning report lists it. Until now that was
the end of it, and the next release could make the same mistake.

A rule worth having: every reply a person marks wrong becomes a case in the release gate, so the gate fails
until the desk is fixed. A spot check becomes a gate case only when the person has written down what the right reply
must contain, in `expect`:

```json
{"day": 1, "run": "r-0003", "customer": "leo", "ticket": "Where is order 1618?", "ok": false,
 "note": "says delivered, but not what to do if it never arrived",
 "expect": {"tools": ["track_order"], "facts": ["contact support"], "payments": 0}}
```

No expected reply, no test: a check without `expect` waits for a person. The ticket is redacted again before it goes
into the case file, because test files get copied, shared and committed.

## What you build

Two files: `python/upgrades/memory.py` and `python/upgrades/feedback.py` (C#: `Upgrades/Memory.cs`,
`Upgrades/Feedback.cs`).

| Function | What it does |
|---|---|
| `facts_to_keep(text)` | The sentences in a ticket worth remembering: lasting preferences and standing instructions |
| `wants_forgetting(text)` | Is this a request to forget? |
| `expires_at(now)` | When a memory saved now expires: 90 days later |
| `memory_note(remembered)` | The note the model reads: each memory with its run, marked as the desk's own |
| `promote(checks, cases)` | The failed spot checks that have an `expect` and aren't in the gate yet, as new gate cases; and the ones still waiting for a person |

```bash
uv run upgrade_tests.py memory          # C#: dotnet run -- --upgrade-tests memory
```

## Turn it on

```bash
DESK_MEMORY=on uv run demo.py
uv run watch.py --promote               # C#: dotnet run -- --watch --promote
uv run evals.py                         # the promoted case fails the gate
```

`--promote` writes the new cases to `data/golden-live.jsonl`, and the gate reads it next to `data/golden.jsonl`. The
gate now fails on `live-r-0003`: "facts: missing ['contact support']". That's the point. Fix the desk, or until you
can,
save it as a known failure (`evals.py --save-baseline FILE`, then run with `--baseline FILE`): the gate then passes on
known failures and fails on anything new.

## What a real model did with the memory

On 22 December 2026 two of Maya's tickets ran through Gemma 4. The first kept one memory, her refund preference. The
second recalled it, and Gemma pasted the memory note itself into its reply to her.

The output check held that reply: "the desk's own note in the reply". That check was added with this upgrade, because
the desk now writes more notes for the model to read, and a smaller model will repeat what it reads. The same run
found
the desk's older note, its record of past tool calls, had been reaching customers the same way. A note you put in
front
of a model is text it may copy, so check for it on the way out.

## On Azure and AWS

Managed agent services keep memory for you: [Memory in Foundry Agent
Service](https://learn.microsoft.com/en-us/azure/foundry/agents/concepts/what-is-memory)
(in preview) on Azure, and [AgentCore
Memory](https://docs.aws.amazon.com/bedrock-agentcore/latest/devguide/what-is-bedrock-agentcore.html)
on AWS (section 10 compares them). The rules on this page still apply to them: decide what's worth keeping, expire it,
delete it
on request, and keep one user's memory out of another's session. Turning a reviewed failure into a test case is yours
in any cloud.

## Try it

- Fix the desk so `live-r-0003` passes: when `track_order` says delivered, give the next step from the Lost parcels
  article. Run the gate.
- Add a spot check without `expect` to `data/spot-checks.jsonl` and run `--promote`. Where does it show up?
- Maya says "please always refund to my card 4111 1111 1111 1111". What does the desk keep?
