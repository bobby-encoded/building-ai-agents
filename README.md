# Building AI Agents in Python and C#

Code for the course and the [blog series](https://bobbyencoded.com/series). It builds one support agent for Ladle &
Loom, a made-up shop, from a twenty-line loop to a desk you could put in front of customers. Every section is built
twice, in Python and in C#, with the same design and the same output.

> **Status:** the code for every section is here and tested. Videos follow.

## Who this is for

You can already write a small program in Python or C#: functions, loops, a class, a JSON file, and running commands in
a terminal. You don't need to know anything about AI or machine learning. Section 0 starts from what a language model
is.

The course has two speeds. Read each section, run it, and move on, and you'll understand how a support agent is built
and why each check is there. Or do the "Try it" exercises as you go and the five upgrades in the capstone, and
you'll have built every part yourself.

## Before you start

| What | Why | Needed for |
|---|---|---|
| Python 3.15 through uv, or the .NET 11 SDK | to run the code | every section (pick one language) |
| A terminal and git | to clone the repo and run commands | every section |
| Ollama with Gemma 4 | a real model on your own machine, free | the `--local` runs, and the capstone's upgrades |
| Ollama with embeddinggemma | real embeddings, free | sections 3, 9 and 13 with `--local`, and the capstone's search |
| 16 GB of RAM | to run Gemma 4 | the local runs only |
| An Anthropic API key with a spending limit | Claude itself | the `--live` runs only, all optional |
| Docker | containers, PostgreSQL and the trace viewer | sections 6 and 12, and the capstone's deploy and its last upgrade |

Nothing in this list costs money except the optional API key.

## How to use this repo

- **One folder per section**, numbered like the blog posts, with `python/` and `csharp/` inside and a `README.md`.
- **Every section runs offline first.** With no API key, a clearly labelled stand-in model runs the code for free.
  The same code runs on a local model through Ollama, or on Claude with a key.
- **Each section README** says what to run, which file does what, and what the output looks like.
- **Versions are pinned** in `pyproject.toml` and `.csproj`, so the code matches what you see.

## Sections

Each section uses only what came before it. The capstone rebuilds the whole desk as one standalone project.

### Your first agent, end to end
| # | Section | What you build |
|---|---|---|
| 0 | [What an agent is](section-00-what-is-an-agent/README.md) | Python and .NET set up, a smoke test, and the agent working its first ticket |
| 1 | [Checks in code](section-01-checks-in-code/README.md) | The tool loop by hand, every stop reason, tool contracts, approval that fails closed, cost and caching, the same loop on a local model |
| 2 | [Workflows](section-02-workflows/README.md) | Chaining with gates, routing, parallel calls, orchestrator and workers, writer and judge |
| 3 | [RAG with citations](section-03-rag/README.md) | Hybrid search, reranking, answers that cite their source, retrieval metrics |
| 4 | [Instructions](section-04-instructions/README.md) | A system prompt in named parts, a linter for it, and whether examples help, measured |
| 5 | [Evals](section-05-evals/README.md) | A golden set, code graders, an LLM judge checked against people, pass^k, a CI gate |
| 6 | [Monitoring](section-06-monitoring/README.md) | One trace per ticket, a daily report, gate, shadow and canary releases, an A/B test, a kill switch, safe model upgrades |

### Going deeper
| # | Section | What you build |
|---|---|---|
| 7 | [MCP](section-07-mcp/README.md) | One support-desk server in Python and C#, clients in both, wired into Claude Code, a token-protected HTTP server |
| 8 | [Human in the loop](section-08-human-in-the-loop/README.md) | An agent that waits days for approval, survives a crash and never acts twice; what the customer and the approver see; autonomy levels |
| 9 | [Cost and reliability](section-09-cost-and-reliability/README.md) | Streaming, caching, routing, retries with jitter, circuit breakers, injection defence, choosing a model to fit a budget |
| 10 | [Context and memory](section-10-context-and-memory/README.md) | A conversation window, long-term memory with citations, forgetting, a context budget per turn, skills, lessons a person approves |
| 11 | [Multi-agent](section-11-multi-agent/README.md) | A router, a supervisor with handoffs, failing specialists, and what each design costs |
| 12 | [The harness](section-12-harness/README.md) | Everything around the model in one place: checks, a policy, a sandbox, budgets, a trace; the same small model gets 2 of 9 tickets right on its own and 8 of 9 in the harness |

### Agents at work
| # | Section | What you build |
|---|---|---|
| 13 | [Security](section-13-security/README.md) | Attacks mapped to the OWASP LLM and Agentic 2026 lists, the lethal trifecta, guardrail layers, a red-team gate; identity, audit and choosing the first agent (`at-work/`) |
| 14 | [Long-running work](section-14-long-running/README.md) | Plans that change when a step fails, work that outlasts a context window, rate limits and fair queues |
| 15 | [Frameworks](section-15-frameworks/README.md) | The same tools in the Claude Agent SDK, the OpenAI Agents SDK and Microsoft Agent Framework, and LangGraph (`langgraph/`, Python) |
| 16 | [Capstone](section-16-capstone/README.md) | The whole support desk as one project: Claude or Gemma in the loop, a release gate that can fail, a deploy, a page to run it from and break it; then a checklist for going live, and five upgrades you build yourself, from measured search to PostgreSQL and Docker Compose |

LangGraph is Python only; everything else runs in Python and C#.

## Setting up your laptop

You only need the language you plan to follow. Every lesson runs offline first with a stand-in model, so you
can do the whole course without an API key and without paying for anything.

**Python 3.15 or newer, through uv.** uv installs Python and each section's packages for you.

```bash
# macOS and Linux
curl -LsSf https://astral.sh/uv/install.sh | sh

# Windows (PowerShell)
powershell -ExecutionPolicy ByPass -c "irm https://astral.sh/uv/install.ps1 | iex"

# then, on any of them
uv python install 3.15
```

**The .NET 11 SDK** for the C# side, from [dotnet.microsoft.com/download](https://dotnet.microsoft.com/download).
Check it with `dotnet --version`.

**Docker** (Docker Desktop on a Mac or Windows), for the Aspire trace viewer (sections 6 and 12), the capstone's
container, and the capstone's last upgrade, which starts PostgreSQL, the trace viewer and two copies of the desk with
`docker compose`. The first `docker compose up --build` downloads a few hundred MB of images.

**Ollama**, for the runs that swap the stand-in for a real model on your own machine: `--local` in sections 1, 3 to 7, 9
and 10 to 14, and the capstone's `DESK_MODEL=local`. Download it from [ollama.com](https://ollama.com), open it, then
pull the model:

```bash
ollama pull gemma4:e4b-it-q4_K_M      # Google's Gemma 4 small model, about 6.6 GB; runs on a laptop with 16 GB of RAM
ollama pull embeddinggemma            # Google's embedding model, about 620 MB: sections 3, 9, 13 and the capstone
```

Two more are optional: `llama-guard3:1b` (about 1.6 GB) for section 13's guard model, and a second chat model such as
`qwen3.5:9b` if you want section 5's judge to be a different model from the one it grades.

To use a different model set `LOCAL_MODEL` (for example `llama3.1:8b`). To point at another OpenAI-compatible
server (LM Studio, vLLM) set `LOCAL_BASE_URL`.

**API keys (optional).** Only the `--live` runs call a paid API.

1. At the repo root: `cp .env.example .env`.
2. Create a key in the [Claude Console](https://platform.claude.com/) and paste it after `ANTHROPIC_API_KEY=`.
3. Set a spending limit in the console before you run anything live, so a loop gone wrong can't run up a bill.
4. `.env` is git-ignored. Never commit it, and never paste a key into code.

**Which sections read `.env`.** Sections 0 to 3, 5 to 9, 15 and 16 read the repo-root `.env` for you. It never overrides
a variable already set in your shell, and an empty line such as `CLAUDE_MODEL=` means "use the default". Sections 4 and
10 to 14 never call a paid API, so they don't read it; for their local-model runs, set
`LOCAL_MODEL` or `LOCAL_BASE_URL` in your shell if you want something other than the defaults.

Most sections go live only when you ask (`--live`). Section 9 and LangGraph (in 15) switch to Claude whenever a key is
set, so remove it from `.env` to keep them offline. The capstone (16) picks its model with `DESK_MODEL` (`claude`,
`local`, or `scripted` for offline runs). Two sections can use other providers, and both are optional: section 3 can
use Voyage AI or OpenAI embeddings (`VOYAGE_API_KEY` or `OPENAI_API_KEY`), and the OpenAI Agents SDK lesson in section
15 runs live on OpenAI (`OPENAI_API_KEY`).

**Check it works.** Run the section 0 check in the language you picked. Commands in this course go one per line,
because Windows PowerShell 5.1 doesn't support `&&`.

```bash
# Python
cd section-00-what-is-an-agent/python
uv run check_setup.py

# C#
cd section-00-what-is-an-agent/csharp
dotnet run
```

On Windows PowerShell, set a variable for one run like this: `$env:AUTO_APPROVE="1"`, then the command on the next
line (and `Remove-Item Env:AUTO_APPROVE` afterwards). The READMEs use the macOS and Linux form,
`AUTO_APPROVE=1 uv run main.py`.

Line endings and Windows: the repo's `.gitattributes` checks every text file out with LF line endings, so files like
the skills in section 10 read the same on every machine. The Python scripts set their output to UTF-8, so
`uv run main.py > out.txt` works on Windows too, ✓ and all.

Both print a ✓ line per tool and `Ready.` With a key in `.env`, add `--live` (Python) or `-- --live` (C#) to send
one short message to Claude.

## Quick start

```bash
git clone https://github.com/bobby-encoded/building-ai-agents.git
cd building-ai-agents
cp .env.example .env          # optional: add ANTHROPIC_API_KEY for live mode

# Python
cd section-00-what-is-an-agent/python
uv run check_setup.py

# C# (from the repo root)
cd section-00-what-is-an-agent/csharp
dotnet run
```

## Switches you'll meet

Every section README lists its own commands. These are the ones that change what a run does:

| Where | Switch | What it does |
|---|---|---|
| 1, 7 | `AUTO_APPROVE=1` | Approve refunds without asking (demos only). With no terminal and no `AUTO_APPROVE=1`, approval says no |
| most sections | `--local` | Swap the stand-in for a real model on your machine through Ollama: free, no key |
| 7 | `MCP_TOKEN`, `MCP_PORT`, `MCP_URL` | The HTTP server refuses to start without `MCP_TOKEN`; `MCP_PORT` sets its port (8000), `MCP_URL` tells the client where it is |
| 16 | `--demo` (C#), `demo.py` (Python) | The walkthrough: one customer's morning through the whole desk |
| 16 | `DESK_MODEL=claude`, `local` or `scripted`; `DESK_EMBED=local` | Who runs the desk's agent loop: Claude, a local model through Ollama, or the scripted test model (offline); embeddinggemma for the on-topic check |
| 16 | `DESK_BUILD=reference` | Run the finished version of the capstone's upgrades instead of your own |
| 16 | `DESK_SEARCH`, `DESK_RELIABILITY`, `DESK_MEMORY`, `DESK_AGENTS`, `DESK_DB=postgresql://...` | Switch on upgrades 1 to 5: the search, the circuit breaker and fallback, memory, the specialists, the shared database |
| 12 | `live`, `context` | The bare loop and the harness on a local model (results vary run to run); four ways to fill the same context window |
| 6 | `DESK_KILL_SWITCH=1` | Every ticket goes to a person without calling the model (also in 13 and 16) |
| any live run | `CLAUDE_MODEL`, `CLAUDE_FAST_MODEL`, `LOCAL_MODEL`, `LOCAL_BASE_URL` | Pick the model. Empty means the default |

## Labs

`labs/` is a separate folder for your own experiments on this code, outside the numbered course. To start one, copy
`labs/_template` to a new folder. [labs/README.md](labs/README.md) says how it works.

```bash
cp -r labs/_template labs/my-lab
cd labs/my-lab/python && uv run lab.py      # offline; C#: cd labs/my-lab/csharp && dotnet run
```

## About

Made by [Bobby Encoded](https://bobbyencoded.com) · YouTube [@bobbyencoded](https://www.youtube.com/@bobbyencoded)

AI tools helped draft parts of this code and these notes. Every lesson runs offline and is tested in both
languages; live runs are marked.

Code is MIT licensed (see [LICENSE](LICENSE)).
