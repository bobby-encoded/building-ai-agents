# Go further: five upgrades

Part of [the capstone](../README.md).

These take parts that the earlier sections taught on their own and put them into the desk. Each one starts as empty
functions in `python/upgrades/` or `csharp/Upgrades/`, with tests that fail until your code works. Do them in any order.

| Upgrade | What you add to the desk | From section |
|---|---|---|
| [1. Search that finds the right article](upgrade-1-search.md) | Vector search, fusion, a key-word reranker and a model reranker; recall and MRR in the gate | 3 |
| [2. Reliability](upgrade-2-reliability.md) | Replies streamed as they're written, a circuit breaker, and a second model when the first is down | 9 |
| [3. Memory and the feedback loop](upgrade-3-memory.md) | What the desk remembers about a customer, with expiry and forgetting; a spot-checked failure becomes a gate case | 5, 6, 10 |
| [4. MCP and a specialist](upgrade-4-mcp.md) | The desk's tools served over MCP, and a hand-off to a specialist agent, measured against the single agent | 7, 11 |
| [5. Two copies and one database](upgrade-5-compose.md) | The desk, PostgreSQL and the trace viewer started together with Docker Compose; the state moves out of SQLite | 6, 8 |

To see where you are:

```bash
uv run upgrade_tests.py search                # Python: search, reliability, memory, mcp or postgres
dotnet run -- --upgrade-tests search          # C#
```

Stuck? `DESK_BUILD=reference` runs the finished version of every upgrade. The code is in `python/reference/` and
`csharp/Reference/`.

## What you need

Nothing here has to cost money.

| | Needed for |
|---|---|
| Python through uv, or the .NET 11 SDK | yes |
| Ollama with `gemma4:e4b-it-q4_K_M` and `embeddinggemma` | for the real-model runs in upgrades 1 to 4, and the desks in upgrade 5 |
| Docker Desktop | upgrade 5, and its PostgreSQL tests |
| An Anthropic key | optional: Claude as reranker (1) or fallback (2) |
| A Voyage or OpenAI key | optional: paid embeddings (1) |

## Why the desk starts with keyword search

The desk searches nine short help articles by key words (BM25). That needs no model and gives the same answer every
time. Upgrade 1 adds the search from section 3 and measures what it buys. The [retrieval lab](../../labs/desk/README.md)
compares the same methods outside the desk.
