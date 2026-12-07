# Change it

Part of [the capstone](../README.md).

Three changes, the way you would make them at work: change something, look at it on the page, and let the release gate
tell you whether it is safe. The first two only touch the files in `data/`, so they are the same for Python and C#.
Stop and start the desk after each change, because it reads those files when it starts.

If you want to go back, `git checkout data` undoes everything in that folder, and `git diff` shows what you changed.

## 1. Teach it something new

Send *Something the help pages do not cover*: "Is the oak board made in Canada?" It goes to a person, because no help
article answers it.

Write the article. Make a file `data/articles/materials.md`:

```markdown
# Materials

## Oak boards

Our oak serving boards are made from Canadian oak and finished with food-safe oil.
```

Restart the desk and send the ticket again. The answer comes from your article and names it. Then run the gate: a new
article can also push the right answer to an old question out of first place, and the gate checks thirty of those.

```bash
uv run evals.py                      # Python
dotnet run -- --evals                # C#
```

It should still say `passed 55/55`.

## 2. Pay small refunds without Sam

Sam has approved a hundred small refunds and never refused one. The shop decides that the desk can pay up to $50 by
itself.

First, an order to try it on. Add this to `data/orders.json`, with a comma after the entry before it:

```json
"1730": {"customer": "leo", "item": "Olive wood spoon", "total": 18.00, "status": "damaged", "carrier_note": ""}
```

Then change `"autonomy": "ask"` to `"autonomy": "act"` in `data/agent.json`. The limit, `act_limit_usd`, is already
there.

Restart, and send this as Leo: *Order 1730 arrived cracked. I'd like a refund.* It is paid at once, and **Refunds paid**
says *paid without a person*, so the records still show that nobody looked at it. Send *A cracked pour-over
set* as Maya. At $64.50 that one still waits for Sam.

Now write down that this is how it should be. Add one line to the end of `data/golden.jsonl`:

```json
{"id": "c-28", "customer": "leo", "ticket": "Order 1730 arrived cracked. I would like a refund.", "expect": {"status": "refunded", "tools": ["lookup_order", "request_refund"], "payments": 1, "facts": ["18.00", "1730"]}}
```

Run the gate. It says `passed 55/56 · failed: judge`. Your refund worked, so read what the judge says about it before
you go on to the third change.

## 3. Fix what the gate found

The judge reads replies the way a customer would. Leo was told *"Done: $18.00 is on its way back to you for order
1730."* The judge's complaint is that it doesn't say what happens next.

The scripted model wrote that sentence. Search for `on its way back to you` in `python/models.py` or `csharp/Models.cs`
and add a sentence that tells Leo what to expect. Run the gate again.

<details><summary>If your sentence says "in 5-7 business days"</summary>

The judge fails it again, for another reason: `'5-7 days' not in evidence`. The number is right, but nobody looked it up
on this ticket, so nothing shows where it came from. Next time it could be a wrong number.
</details>

<details><summary>One that passes</summary>

*"Done: $18.00 is on its way back to you for order 1730. You'll get an email when the payment has gone through."*

The gate says `passed 56/56`. With a real model you would change the instructions in `data/system-prompt.md` instead, and
run the gate to see whether the replies follow them.
</details>

## If you want more

- c-08 in the gate compares two replies word for word, and a real model never uses the same words twice. Compare what the
  tools returned instead. It is in each run's `evidence`.
- Set `p95_seconds` to `2.0` in `data/budget.json` and run the gate on a real model. Name one change to the design that
  would meet it before you put the number back.
- `uv run backlog.py` turns away "Do you ship to Australia?" as nothing to do with the shop. Find out why, and run it
  again with `DESK_EMBED=local`.
- Each earlier reply reaches the model with a line that says what the tools really did (`desk_note` in `desk.py`). Leave
  that line out, play the [walkthrough](walkthrough.md) on a real model, and read the fourth ticket.
- Fill in a copy of the [discovery brief](../discovery-brief.md) for an agent you would like at your own work.

The [five upgrades](upgrades.md) are the bigger pieces.

Next: [before real customers](before-real-customers.md).
