# Labs

A lab is one question about this code, answered in one folder. It ends in a results table, and every real number in
it comes with the exact command and the date it ran. Labs sit outside the numbered sections: nothing in a section
depends on them, and no section changes to suit one.

```
labs/
  kit/python/lab_kit.py     thin wrappers over the sections' own code (tests: kit/python/tests.py)
  kit/csharp/LabKit.cs      the same wrappers in C# (LabKit.csproj compiles the section files in; tests: Tests.cs)
  _template/                the hello lab: copy this folder to start one
  check.py                  runs a lab offline in Python and C# and diffs the output
  desk/                     which search the capstone desk should keep: BM25, hybrid, or hybrid with a reranker
```

## What the kit gives you

Every function calls a section's own code. The only new code is `table()`, a small printer that pads each column to
its widest cell, so Python and C# print the same characters.

| Kit (Python / C#) | Calls | From |
|---|---|---|
| `golden()`, `tickets()` / `Golden()`, `Tickets()` | the 13 golden cases and the 40 tickets | section 5 (5.1, 5.2) |
| `rag_golden(split)` / `RagGolden(split)` | `load_golden` over `golden.json` (`dev` or `held_out`) | section 3 (3.6) |
| `model(kind).ask(system, user)` / `Model(kind).Ask(...)` | `offline`: section 5's triage stand-in; `local`: section 1's local adapter; `live`: section 5's Claude call | sections 1 (1.9) and 5 |
| `grade(case, kind)` / `Grade(...)` | every check for one golden case | section 5 (5.3 to 5.5) |
| `repeat(kind, n)`, `describe(runs)`, `bootstrap(...)` | repeated runs, the range and the 90% interval | section 5 (5.6) |
| `cost(model, tokens_in, tokens_out)` / `Cost(...)` | `cost_usd` and the price table | section 9 |
| `load_env(path)` / `LoadEnv(root)` | the repo-root `.env` rule: the shell wins, empty values are skipped | section 9 |
| `mode(argv)`, `mode_line(kind)`, `check(kind)` | `--local` and `--live`; offline when neither is given | |

`model(kind).ask` returns the text, input and output tokens, and the stop reason. The stand-in counts tokens the way
section 5 does (about four characters per token); a local model reports its own counts.

Several sections use the same file names (`llm.py` in 8 and 9, `local_model.py` in 1 and 14, `tests.py` in all of
them). So the Python kit loads each file by its path under its own name (`s05_sut`, `s09_llm`, `s01_local_model`)
instead of putting section folders on the import path. The C# kit compiles the files in with
`Compile Include ... Link=` and leaves out every `Program.cs` and
`Tests.cs`. `LocalModel` exists in sections 1, 13, 14 and 16; the kit uses section 1's.

One C# detail: section 9's `DotEnv.Load` finds the `.env` by walking up from the app's folder until it reaches
`section-09-cost-and-reliability`. A lab's build folder never sits under it, so `LoadEnv` points the app's folder there for that
one call and then puts it back. The rule itself stays section 9's.

## Start a lab

```bash
# from the repo root
cp -r labs/_template labs/routing-compared
(cd labs/routing-compared/python && uv run lab.py)    # offline
(cd labs/routing-compared/csharp && dotnet run)       # the same table from C#
python3 labs/check.py routing-compared                # both languages must print the same
```

Then change the experiment function in both languages, add a test for anything you add beyond calling the kit, and
write what you found in the lab's README. [_template/README.md](_template/README.md) walks through the hello lab.

## The rules

- Offline by default. A lab runs on the stand-in unless you pass `--local` or `--live`, even when `.env` holds a key.
- The first line of every run says the mode: `mode: offline stand-in`, `mode: local model: NAME` or `mode: live: MODEL`.
- Python and C# print the same offline output. `check.py` proves it.
- Real numbers only. A number from the stand-in is never presented as what a model does. A real run is written up as
  "one run of gemma4:e4b-it-q4_K_M on DATE" with the exact command.
- No paid API calls unless you pass `--live` yourself. `check.py` runs with `ANTHROPIC_API_KEY` set to empty.
- Never edit a section to suit a lab. If the kit can't reach something, wrap it; don't copy it.

## Ideas

Not built yet. Each would be one folder:

- Routing compared: section 9's embedding router against a tiny trained classifier and a hosted decision classifier
  such as Jev, on the same tickets.
- Context rot: how answers change as the history and the number of tools grow.
- Judge agreement across local models: the same replies graded by two or three judges, checked against the human
  labels.
- pass^k on a real model: how often a local model gets the same ticket right every time.
- Cost per resolved ticket, by model.
