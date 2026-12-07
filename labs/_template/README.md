# Hello lab

The smallest lab that uses the whole kit. It asks one question: how does the triage system from section 5 do on
the 13 golden cases, run three times?

```bash
(cd python && uv run lab.py)          # offline stand-in
(cd csharp && dotnet run)             # the same, from C#
(cd python && uv run lab.py --local)  # a local model through Ollama instead; C#: dotnet run -- --local
```

What it does, in `experiment()` (`Experiment()` in C#):

1. Loads section 5's golden cases with `kit.golden()`.
2. Runs every case through section 5's graders three times with `kit.repeat(kind, 3)`, and works out a 90% interval
   with section 5's bootstrap.
3. Sends each case's ticket once more, with section 5's triage prompt, through `kit.model(kind)`, and adds up the
   tokens.
4. Prices those tokens with section 9's table, as if `claude-haiku-5-5` had answered them.

Offline it prints:

```
mode: offline stand-in
Hello lab · section 5's golden set, graded by section 5's graders

  model             cases  repeats          passed  90% interval  tokens  est. cost
  ----------------  -----  -------  --------------  ------------  ------  ---------
  offline stand-in     13        3  13/13 to 13/13  100% to 100%    2176  $0.000441

  est. cost: what claude-haiku-5-5 would charge for these tokens (section 9's price table), not a bill.
```

The stand-in is rules, not a model, so it answers the same way every time and the range is one number. That's the
point of an offline run: it shows the lab works end to end, for free. The numbers that mean something come from
`--local` or `--live`, and the token column is a real count only with `--local` or `--live` (the stand-in estimates).

With `--local`, section 5 runs its own local path for the graded runs, and the token pass goes through section 1's
local adapter. Expect it to take a while: about a hundred model calls.

## Make it yours

1. Copy this folder next to it: `cp -r labs/_template labs/my-question`.
2. Change `experiment()` in `python/lab.py` and `Experiment()` in `csharp/Program.cs`. Keep the first line
   (`mode_line`) and keep the result in `kit.table`.
3. Run `python3 labs/check.py my-question` from the repo root. Python and C# must print the same offline.
4. Rewrite this README: the question, the command, the table, and the date of any real run.
