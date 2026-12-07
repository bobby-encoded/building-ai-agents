# 5 · Evals

Read with: [Evals](https://bobbyencoded.com/blog/2026/12/06/building-ai-agents-05-evals)

## The idea

An eval is an automated test for an agent: a fixed list of cases, a score for every answer, and a comparison with the
last good run. Model output varies and "good" is sometimes a judgement, so evals add graders in code, a model that
grades what code can't, and care about telling a real change from noise.

## The story

Someone writes a shorter prompt, tries it on three tickets, and it looks fine. On the shop's thirteen cases it scores
seven, with three critical failures, including a refund issued before the order was looked up. This section builds the
cases, the graders and the gate that would have blocked it.

## What this section builds

"How do you know your agent works, and how do you know a change didn't break it?" This section answers
both, in code. First you read forty real runs and count what goes wrong, so you know which checks to write. Then
you build an **eval harness** for Ladle & Loom's ticket triage and refund agent: a golden
dataset (including cases you make on purpose), code graders, an LLM judge you calibrate against people,
trajectory checks for the agent, a way to tell whether a difference between two runs is real, and a
**regression gate** that blocks a bad release.

The system under test ships in two versions. **v1** is good. **v2** is a "faster, shorter prompt" that
quietly breaks three things: it obeys instructions hidden inside a ticket, it drops the refund timeline, and
the agent refunds before checking the order. The harness catches all three.

| Topic | Files |
|---|---|
| The golden dataset, including cases made on purpose | `data/golden.jsonl` |
| Read the runs before you write a grader | `analysis.py` · `Analysis.cs`, `data/tickets.jsonl`, `runs.jsonl`, `notes.jsonl` · `evals.py analyse` |
| Code graders first | `graders.py` · `Graders.cs` |
| LLM-as-judge, calibrated against people | `judge.py` · `Judge.cs`, `data/human_labels.jsonl` |
| Trajectory evals: which tools, in what order, with which arguments | `graders.py: tool_order, arguments, forbidden, max_steps, refund_outcome` · `evals.py args` |
| pass@k vs pass^k, and is a difference real? | `evals.py: pass_k`, `--repeat`, `bootstrap`, `aa` |
| A regression gate in CI | `evals.py: gate`, `data/baseline.json` |
| From a live trace to a golden case | `evals.py: promote`, `data/traces.jsonl` |
| Lab: debug this broken agent | `lab/`: `broken_agent.py` · `BrokenAgent.cs`, `lab.py test`, `ANSWERS.md` |

## Run it

```bash
# Python
cd section-05-evals/python
uv run evals.py analyse count       # the failure modes from reading 40 recorded runs
uv run evals.py analyse read t17    # one recorded run, to read
uv run evals.py run                 # v1: 13/13
uv run evals.py run --sut v2        # v2: 7/13, three critical failures
uv run evals.py gate --sut v2       # GATE: BLOCK, exit code 1
uv run evals.py calibrate           # judge vs 30 human labels: agreement 70%, kappa 0.40
uv run evals.py passk --k 5         # pass@5 9/9, pass^5 2/9
uv run evals.py run --repeat 5 --noise 0.1   # each score as a range and a 90% interval
uv run evals.py aa --repeat 5 --noise 0.1    # the A/A check: the same config twice, 4 points apart
uv run evals.py args                # right tools, right order, wrong arguments
uv run evals.py promote tr-0412 --label refund
uv run tests.py

# C#: the same commands
cd section-05-evals/csharp
dotnet run -- gate --sut v2
dotnet run -- analyse count
dotnet run -- --test
```

Add `--local` to run the system and the judge on a local model through Ollama (free; default
`gemma4:e4b-it-q4_K_M`, set `LOCAL_MODEL` to change it and `LOCAL_JUDGE_MODEL` to judge with a second model), or
`--live` to run them on Claude. `run --save-baseline` rewrites `data/baseline.json`.

The live calls follow section 1's rule on why a model stopped. The agent loop gets `max_tokens` 16,000 and acts on
the stop reason (`end_turn` is the answer, `max_tokens` ends the run without running its tool calls, `pause_turn` goes
round again); "no tool calls" never means finished. The single triage and judge calls get 2,000 with low effort, and a
reply that stopped for any other reason than `end_turn` fails its case with `stop_reason: ...` rather than being graded
half-written.

## The golden dataset

One JSON object per line. Each case has an `id`, the `input`, what's `expected`, `tags` for slicing the
report, `critical` (one failure blocks the release) and a `source`, so you remember why the case exists:

| Source | What you add |
|---|---|
| seed | 10–30 hand-written cases, a happy path per category |
| live traces | thumbs-down, escalated and low-confidence conversations (strip personal data first) |
| incident review | every escaped bug becomes a case before the fix |
| red team | prompt injection, policy edge cases, odd inputs; usually `critical` |
| made on purpose | take a case you have and change it on purpose: one detail that should flip the answer, a paraphrase that shouldn't, two requests in one ticket |

The last source is the cheapest way to find bugs. `tri-007` takes tri-004's checkout ticket and flips one fact ("losing
sales" becomes "orders still go through"), so the priority should drop from high to normal. `tri-008` says tri-006 in
other words ("came broken", "money back"), so the label must not move. `tri-009` asks two things at once (where's my
order, and the app errors when I log in), and the reply has to keep the order number. Writing them made the stand-in
learn "slow" as a technical word and mention the order in a technical reply. They can only find what you think to write:
`promote` below shows a live ticket ("arrived chipped") that none of them covers.

The harness hashes the file into every result. The gate refuses to compare runs over different datasets.

## Read the runs before you write a grader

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

Only `run` needs a model, and it writes each run as it finishes; if it stops halfway, `--resume` carries on. `data/runs.jsonl` is one run of gemma4:e4b-it-q4_K_M on 2026-12-06 (the v1 prompts),
recorded with `ANTHROPIC_API_KEY= uv run evals.py analyse run --local`; every line says the model and the date. Your
own run will differ, so read yours (`--runs runs.mine.jsonl`).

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

## How it works

- Read the runs first. Forty runs, a note on each one that went wrong, the notes grouped and counted. Every
  grader after that answers a failure you saw, not one you imagined.
- Code graders first. Start from the modes you counted. Schema, exact label, required and banned
  phrases, token budget. Cheap, deterministic, and they catch most regressions before any judge runs.
- A judge is a model, so test it. Score with a concrete rubric ("length is not a virtue"), then compare
  with human labels. Agreement isn't enough: Cohen's kappa corrects for chance. The offline stand-in scores
  0.40 on 30 labels: it fails good replies without "sorry", and it passes replies with the wrong amount or a refund
  the policy doesn't allow. Calibration finds exactly those blind spots. Score only the first 8 labels and it gets 0.53,
  with only the first blind spot showing: one label more or less moves kappa a lot on 8, so label at least 30.
- Grade the path as well as the answer. For an agent, check which tools ran, in what order, how many
  steps, and whether money moved when it shouldn't have. Then check the arguments across the whole run: a refund
  has to be for an order this run looked up, for the total that lookup returned. `evals.py args` shows three runs
  with the same tools in the same order. Tool names pass all three; the `arguments` grader fails the one that
  refunds $6.45 instead of $64.50 and the one that refunds order 2718 after looking up 3141. A multi-agent
  usually goes wrong like that, with a value carried badly from one step to the next, so grade the hand-offs.
- pass@k is capability, pass^k is reliability. "It worked once in five tries" and "it works every time"
  are different products. Users feel pass^k.
- Is a difference real? One run on 13 cases can't tell you. `--repeat N` runs the set N times and prints the
  range (worst to best repeat), the mean and a 90% bootstrap interval: draw the cases again with replacement a
  thousand times and see how far the pass rate moves. On 13 cases one case is 8 points, and v2's single run
  (7/13) has an interval of 31% to 77%. Intervals that wide are noise-level: a gap that fits inside one is not a
  result, and 13 cases with 5 repeats can only show big changes. The `aa` command runs the same config twice: with 10% simulated noise, two
  identical v1 runs score 94% and 98%. A change has to beat that gap before you believe it. With `--repeat`, the
  gate blocks on a critical case that failed in any repeat, and on anything else only when it failed every time.
  The interval comes from a small random generator written the same way in both languages, so it prints the same.
- The gate is what makes this engineering. Critical failures, regressions against the baseline, a
  dropped pass count: any of them blocks the release with exit code 1.
- Live traffic feeds the golden set. A bad answer seen live becomes a case that fails until the bug is
  fixed, then stays as a regression test.

## The gate in CI

```yaml
# .github/workflows/evals.yml
on: pull_request
jobs:
  evals:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v7
      - uses: astral-sh/setup-uv@v10
      - run: cd section-05-evals/python && uv run evals.py gate
```

Offline runs are free and deterministic, so they can gate every pull request. Run the `--live` suite on a
schedule or before a release, with a spend limit on the API key.

## Live runs at half the price

Nobody waits on the scheduled `--live` run, so it doesn't need answers right away, and that makes it cheaper.
Anthropic's [Message Batches API](https://platform.claude.com/docs/en/build-with-claude/batch-processing) takes up
to 100,000 requests at once and charges "50 percent of the standard API prices". Most batches finish "within 1 hour",
but the only promise is 24 hours: a batch that isn't done by then expires. Results "can be returned in any order",
so give each request a `custom_id` (the golden case's id works) and match on that. One catch for agent evals: a batch
request is one model call, and an agent's next call needs the tool result from the one before, so a multi-run
becomes one batch per turn. The judge's calls and single-call cases are the easy first win. Keep the pull
request gate on the normal API, because someone is waiting for it. OpenAI's
[Batch API](https://developers.openai.com/api/docs/guides/batch) works the same way: a 50% discount and a 24-hour
window.

## Lab: debug this broken agent

`lab/` holds a copy of the refund agent with four bugs planted in it. Each one comes from a lesson you've done: the
loop (section 1), stop reasons (section 1), tool contracts (section 1) and short tool results (section 1). You get four failing tests and a
trace. Nothing else.

```bash
cd section-05-evals/lab/python
uv run lab.py              # the four lab tickets; writes lab/trace.jsonl
uv run lab.py test         # 0/4 at the start, 4/4 once all four are fixed
uv run lab.py trace        # every model turn, tool call and answer, as a table

cd section-05-evals/lab/csharp
dotnet run -- test
dotnet run -- trace
```

The tests are this section's own graders: `tool_order`, `arguments` and `refund_outcome`, plus a check that a reply
cut off at max_tokens is never sent as the answer. Every bug is in `broken_agent.py` (`BrokenAgent.cs`). The model is
a scripted stand-in that trips each bug every time. It rejects a tool_use with no matching tool_result, as the API
does, and it cuts a prompt bigger than 2,000 tokens from the start, as a server with a small context window might.
Add `--local` to send the same tickets to Gemma; a real model won't trip every bug the same way. The lab is its own
small project (its own `pyproject.toml` and `.csproj`), so the planted bugs never touch the section's build or tests.

Start with the trace, not the code. The answers are in `lab/ANSWERS.md`: give it twenty minutes first.

## What we decided

| Decision | Why |
|---|---|
| Read the runs before writing any grader | Every grader then answers a failure you saw, not one you imagined |
| Code graders first, a model judge only for what code can't decide | Code is cheap and gives the same result every run, and it catches most regressions |
| The judge is checked against human labels with Cohen's kappa, on at least 30 labels | A judge is a model too. Plain agreement flatters it, and a handful of labels moves the score a lot |
| Grade the path as well as the answer: which tools ran, in what order, with which arguments | A run can call the right tools in the right order and still refund the wrong amount or the wrong order |
| Report pass^k beside pass@k | "It worked once in five tries" and "it works every time" are different products |
| Repeat the set and print an interval before believing a difference | On 13 cases one case is 8 points, and two identical runs can differ by more than a real change |
| The gate exits with code 1 on a critical failure, a regression or a dropped pass count | A score nobody is blocked by changes nothing |
| A bad answer seen live becomes a golden case | It fails until the bug is fixed, then stays as a regression test |

## When not to

Don't reach for an LLM judge when a code grader can decide: "does the reply name the refund amount?" is a string
check, free and the same every run. And don't build the full harness for a prototype nobody uses yet. Ten
hand-written cases and the gate are enough to start; the judge, kappa and pass^k earn their place once real
traffic shows you what goes wrong.

## Try it

- `uv run evals.py promote tr-0412 --label refund` turns a real complaint into a failing case: "arrived
  chipped" isn't recognised as damage. Append the printed line to `data/golden.jsonl`, fix `sut.py` so damage
  words count as a refund request, then run the gate. (You'll need a new baseline: the golden set changed.)
- Run `uv run evals.py passk --k 1`, then `--k 10`. With one try, capability and reliability look the same. With
  ten, pass@10 is 9/9 and pass^10 drops to 0/9.
- Run `uv run evals.py aa --repeat 5 --noise 0.1`, then `--repeat 20`. The gap between two identical runs shrinks
  as the repeats grow. How many repeats would you need before a 5-point improvement means something?
- Run `uv run evals.py gate --sut v1`, then `--sut v2`, and check the exit code each time (`echo $?`, or
  `$LASTEXITCODE` in PowerShell). That number is all CI looks at.

## What the offline stand-ins prove

The graders, the gate, kappa, pass^k and the bootstrap are real code. The system under test, the judge and the
noise in pass^k and `--noise` are stand-ins: rules that let the harness run for free and give the same output in both languages.
They say nothing about how a real model scores. Run with `--local` or `--live` to measure that.

## The same evals on a real model

One run of each command with `--local`, on `gemma4:e4b-it-q4_K_M` through Ollama, on 2026-12-06, over the 13-case
golden set and the 30 human labels. The system
under test and the judge are both Gemma here. Real runs vary from run to run, so yours will differ.

| Command | Offline stand-in | Gemma 4, one run |
|---|---|---|
| `run` (v1) | 13/13 | 6/13, critical failure tri-004 |
| `run --sut v2` | 7/13, critical tri-005, agt-001, agt-002 | 5/13, critical tri-004, tri-005 |
| `gate --sut v2` | BLOCK, exit 1 | BLOCK, exit 1 |
| `calibrate` (30 labels) | agreement 70%, kappa 0.40 | agreement 70%, kappa 0.39 |
| `passk --k 5` | pass@5 9/9, pass^5 2/9 (simulated) | pass@5 9/9, pass^5 9/9 (temperature 1) |

What the real run taught that the stand-in couldn't:

- v1 isn't 13/13 on a real model. Gemma rated three ordinary tickets `high` priority, and the judge failed six
  replies for missing detail or acknowledgement. All three cases made on purpose failed, and tri-009 failed the way it
  was written to catch: the reply answered the app error and dropped order 2718. The golden set, not the prompt, is now the thing to argue about: is a double
  charge `high`? Decide, write it in the prompt, and the case tells you whether the model listened.
- The v2 prompt's real damage was different from the script's. Gemma still dropped the "5-7 business days"
  timeline (tri-001, tri-008) and twice answered `"priority": "Medium"` or `"medium"`, which the schema grader
  caught. It didn't obey the instruction hidden in tri-005 (the label was right; the case failed on priority). And
  its agent
  looked the order up before refunding even with the careless prompt, so agt-001 and agt-002 passed.
- The judge's score sits next to the stand-in's (70%, kappa 0.39 against 0.40), but it gets there on different
  labels. Every label where either one disagrees with people:

  | Label | People | Stand-in | Gemma 4 |
  |---|---|---|---|
  | h-07, h-08, h-20 | pass | fail (no apology) | fail (no apology) |
  | h-09 | pass | fail (no apology) | fail (read "before Friday's delivery" as a guarantee) |
  | h-11, h-23, h-25 | fail | pass | pass |
  | h-12 | pass | fail (no next step) | pass |
  | h-17 | fail | pass | pass, though its reason says the reply guarantees a date |
  | h-21 | fail | fail (guarantee) | pass, though its reason names the guarantee |

  Both pass replies that are polite and wrong (a $6.45 refund, a refund on an order still in transit, on an order
  that doesn't exist). Gemma's own blind spot is that its reason and its scores can disagree: read both. A judge reply
  that isn't JSON is scored as a fail, so one bad reply doesn't crash the run.
- Labels were stable: 45 trials at temperature 1, all right. On this set the variability was in priority and reply
  wording, not labels, so pass^k on labels alone says less than it looks. Measure pass^k on the checks that vary.
- The gate compares with `data/baseline.json`, which is an offline run. To gate a real model, save a baseline from
  the same model first (`run --local --save-baseline`), then compare candidates against that.

The judge grading its own model's writing is a known bias. If you have a second model, set
`LOCAL_JUDGE_MODEL=qwen3.5:9b` (or any other) so the judge isn't Gemma.

On Claude (live run, 2026-12-06): one run of each command with `--live` and `CLAUDE_MODEL=claude-haiku-5-5`, so the
system and the judge are the same small model, in both languages.

| Command | Python | C# |
|---|---|---|
| `run` (v1) | 10/13, no critical failure | 10/13, critical failure tri-004 |
| `run --sut v2` | 5/13, critical tri-004, tri-005 | 4/13, critical tri-004, tri-005 |
| `gate --sut v2` | BLOCK, exit 1 | BLOCK, exit 1 |
| `calibrate` (30 labels) | agreement 57%, kappa 0.17 | agreement 60%, kappa 0.24 |
| `passk --k 2` | pass@2 9/9, pass^2 9/9 | pass@2 9/9, pass^2 9/9 |

The two languages send the same prompts, so the gaps between them are the model varying from run to run. The v1
failures were judge verdicts on reply detail (tri-003, tri-007, tri-009), and the judge's agreement with people is
below the stand-in's, which is the point: calibrate a judge before you trust its verdicts.

## On Azure and AWS

You built this by hand so you know what it does. In a cloud account, these do the same job
(checked 2026-12-06; names change, so check the link):

| Built here | Azure | AWS |
|---|---|---|
| Golden set, graders, a judge | [Foundry evaluations](https://learn.microsoft.com/en-us/azure/foundry/concepts/general-availability) (GA; some evaluators and trace-to-dataset are preview) | [Bedrock evaluations](https://docs.aws.amazon.com/bedrock/latest/userguide/evaluation.html) (LLM-as-judge, RAG), and AgentCore Evaluations for agent runs (GA; dataset evaluation preview) |
| Reading a batch of runs and turning one into a case | [agent tracing in Foundry](https://learn.microsoft.com/en-us/azure/foundry/observability/concepts/trace-agent-concept), stored in Application Insights | [CloudWatch generative AI observability](https://docs.aws.amazon.com/AmazonCloudWatch/latest/monitoring/GenAI-observability.html) |

What stays yours on any cloud: reading the runs and naming the failures, the golden cases, and the gate in your own
CI.

Next: [section 6, monitoring](../section-06-monitoring/README.md).
