# Every command

Part of [the capstone](../README.md). Run the Python ones from `python/` and the C# ones from `csharp/`.

| What it does | Python | C# |
|---|---|---|
| Start the desk and its page | `uv run uvicorn app:app --port 8000` | `dotnet run` |
| Use a running desk from the terminal | `uv run client.py` | `dotnet run -- --client` |
| Run the tests | `uv run tests.py` | `dotnet run -- --test` |
| Run the [release gate](release-gate.md) | `uv run evals.py` | `dotnet run -- --evals` |
| Run it on a desk with two planted bugs | `uv run evals.py --variant broken` | `dotnet run -- --evals --variant broken` |
| Run it with one reply check taken out | `uv run evals.py --variant without-markup` | `dotnet run -- --evals --variant without-markup` |
| Play the [ten-minute walkthrough](walkthrough.md) | `uv run demo.py` | `dotnet run -- --demo` |
| Print the [morning report](day-one-and-after.md) | `uv run watch.py` | `dotnet run -- --watch` |
| Work through a queue overnight, and stop halfway | `uv run backlog.py --crash-after 4` | `dotnet run -- --backlog --crash-after 4` |
| Carry on with that queue | `uv run backlog.py` | `dotnet run -- --backlog` |
| Test an [upgrade](upgrades.md) | `uv run upgrade_tests.py search` | `dotnet run -- --upgrade-tests search` |

The gate ends with exit code 1 when a check fails, so a build can stop on it. The morning report does the same when
something needs a person.

## Use a real model

`DESK_MODEL` chooses the model. Without it, everything runs on the scripted one, even if there is a key on your machine.
The first line the desk prints, and the top of the page, say which one is in use.

**On your own machine, free.** You need [Ollama](https://ollama.com) with `gemma4:e4b-it-q4_K_M`, and `embeddinggemma`
for the check that a ticket is about the shop.

```bash
DESK_MODEL=local DESK_EMBED=local uv run uvicorn app:app --port 8000
```

**Claude, paid.** Copy `.env.example` to `.env` and set `ANTHROPIC_API_KEY`, with a spending limit on the key.

```bash
DESK_MODEL=claude uv run uvicorn app:app --port 8000
```

`CLAUDE_FAST_MODEL` (`claude-haiku-5-5` unless you change it) answers every ticket. `CLAUDE_MODEL`
(`claude-sonnet-5-5`) gets the replies that the reply check held back.

For C#, put the same settings in front of `dotnet run`. In PowerShell, set them first: `$env:DESK_MODEL = "local"`.

A real model answers in its own words and makes its own mistakes, so some exercises will look different.
