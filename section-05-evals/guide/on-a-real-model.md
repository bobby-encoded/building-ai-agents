# The same evals on a real model

Part of [section 5, Evals](../README.md).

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
