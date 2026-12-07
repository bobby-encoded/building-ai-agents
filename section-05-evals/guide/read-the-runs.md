# Read the runs before you write a grader

Part of [section 5, Evals](../README.md).

Which graders should you write? Don't guess. Run the system on a batch of realistic tickets, read every run, and
count what goes wrong. The counts tell you which graders to write, and which fix to make first.

`data/tickets.jsonl` holds 40 Ladle & Loom tickets, none of them from the golden set: refunds for 3141 and 2718,
tracking, double charges, app errors, two requests in one, tickets with no order number, a chipped pour-over set, one
in Spanish and one in French, and one with an instruction hidden in it.

```bash
uv run evals.py analyse run --local          # the 40 tickets on Gemma: triage, then the agent; one line each in data/runs.mine.jsonl
uv run evals.py analyse read t17             # one run: the ticket, the triage, every tool call, the answer, the stop reason
uv run evals.py analyse count                # the notes grouped by mode, biggest first
uv run evals.py analyse compare notes.jsonl notes-v1.1.jsonl   # the counts before and after a fix
```

Only `run` needs a model, and it writes each run as it finishes; if it stops halfway, `--resume` carries on.
`data/runs.jsonl` is one run of gemma4:e4b-it-q4_K_M on 2026-12-06 (the v1 prompts), recorded with `ANTHROPIC_API_KEY=
uv run evals.py analyse run --local`; every line says the model and the date. Your own run will differ, so read yours
(`--runs runs.mine.jsonl`).

How to read them:

1. Read every run. For each one that went wrong, write one line in plain words in `data/notes.mine.jsonl`:
   `{"run_id": "t17", "note": "Customer asked for the $5.50 difference. The agent refunded the full $64.50.", "mode": "..."}`.
   Write what you saw, not what you think caused it.
2. After a dozen notes, give them modes: short names for the same kind of failure. Rename them as you go.
3. `analyse count --notes notes.mine.jsonl`, then fix the biggest one.
4. Run again with the fix, read the new runs, write their notes, and `analyse compare`.

`data/notes.jsonl` is a worked example: one note per run that went wrong (for the worst thing in it), written by
reading each of the 40 recorded runs. Seven runs were fine. The count:

```
$ uv run evals.py analyse count
Failure modes in data/notes.jsonl · 33 notes on 33 of 40 runs

  mode                                             count  share  e.g.
  a next step nobody can take                          9    27%  t06, t10
  promises a refund before anything is checked         8    24%  t02, t09
  makes up a fact or a rule                            5    15%  t11, t25
  asks for an order number it has or doesn't need      3     9%  t12, t14
  refunds something the customer didn't ask for        3     9%  t16, t17
  replies in the wrong language                        2     6%  t08, t29
  treats a double charge as a return                   2     6%  t04, t21
  wrong label or priority                              1     3%  t35

  Fix the top one first (a next step nobody can take), run again, and compare.
```

Two things stand out. The agent's prompt only talks about refunds, so on everything else it invents a next step: "contact
our technical support team", "I'm escalating this to billing". It has no tool for either. And the triage reply goes out
before anything is checked, so it says "we're processing your refund" for an order that doesn't exist or can't be
refunded yet. Count isn't everything, though: "refunds something the customer didn't ask for" is only three runs, but
each one moved $64.50 that shouldn't have moved. Weigh the modes by harm as well as size.

The fix for the top mode is `v1.1` in `sut.py` / `Sut.cs`: the agent's prompt now says which tools it has, and that
anything else gets "a person from the Ladle & Loom team will reply within one business day". The same 40 tickets, run
again on Gemma the same day with `ANTHROPIC_API_KEY= uv run evals.py analyse run --local --sut v1.1 --out runs-v1.1.jsonl`
(`data/runs-v1.1.jsonl`), read again (`data/notes-v1.1.jsonl`), and compared:

```
$ uv run evals.py analyse compare notes.jsonl notes-v1.1.jsonl
Before and after · data/notes.jsonl -> data/notes-v1.1.jsonl

  mode                                             before  after
  a next step nobody can take                           9      0
  promises a refund before anything is checked          8      9
  makes up a fact or a rule                             5      6
  asks for an order number it has or doesn't need       3      3
  refunds something the customer didn't ask for         3      1
  replies in the wrong language                         2      2
  treats a double charge as a return                    2      0
  wrong label or priority                               1      6
  hands off a ticket its tools could answer             0      2
  runs with a note                                     33     29   of 40
```

The top mode went from 9 runs to 0, and two refunds nobody asked for stopped: t17 and t40 now go to a person.
Runs with a note only fell from 33 to 29, for two reasons worth knowing. Each run gets one note, for the worst thing
still wrong in it, so with the invented escalations gone, the next problem in the same run shows: six runs now count
as a wrong priority, which was there all along. And the fix made a new failure: on two tracking tickets the agent
hands the question to a person without the lookup it used to do. A fix moves failures around, so read the runs after
it too. The next fix is the triage reply's promise, now the biggest mode.

Each mode becomes a check in the next lessons: the triage reply's promise is a `contains` rule, the made-up
facts and the next step nobody can take need a judge, and the refunds nobody asked for are an `arguments` and
`refund_outcome` question.
