import os
import sys
from pathlib import Path

import cost
import local_model
import tool_design
from approval import approve
from loop import run
from models import ClaudeModel, ScriptedModel
from tools import AUDIT_LOG, TOOLS

DEFAULT_ASK = "Order 3141 arrived cracked. I'd like a refund please."
FLAGS = {"--live", "--local", "--compare", "--tools", "--cache"}
STAND_IN = "scripted stand-in (offline, not a real model)"


def load_dotenv(path: Path) -> None:
    if path.exists():
        for line in path.read_text().splitlines():
            key, _, value = line.strip().partition("=")
            if value and not key.startswith("#") and key not in os.environ:
                os.environ[key] = value


def cost_line(model) -> str:
    u = model.usage
    tokens = f"{tool_design.plural(model.calls, 'model call')}, {u.prompt:,} tokens in, {u.output_tokens:,} out"
    if isinstance(model, ScriptedModel):
        return f"{tokens}, about ${cost.cost_usd(u):.4f} at Sonnet 5.5 prices (estimated: the stand-in counts characters)"
    if isinstance(model, local_model.LocalModel):
        return f"{tokens}. $0 on your machine; about ${cost.cost_usd(u):.4f} at Sonnet 5.5 prices"
    return f"{tokens} ({u.cache_read:,} read from cache), ${cost.cost_usd(u, model.model):.4f} at {model.model} prices"


def ticket(model, label: str, ask: str, log=print) -> str:
    AUDIT_LOG.clear()
    print(f"Customer: {ask}")
    print(f"Model:    {label}\n")
    answer = run(model, ask, TOOLS, approve, log=log)
    print(f"\nAgent:    {answer}")
    print(f"Audit:    {AUDIT_LOG or 'no irreversible actions'}")
    print(f"Cost:     {cost_line(model)}")
    return answer


def need_local() -> None:
    problem = local_model.available()
    if problem:
        print(f"✗ {problem}")
        sys.exit(1)


def compare(ask: str) -> None:
    need_local()
    rows = []
    for model, label in ((ScriptedModel(), STAND_IN), (local_model.LocalModel(), f"{local_model.MODEL} (local, real)")):
        calls: list[str] = []
        def log(line: str) -> None:
            print(line)
            if line.startswith("→ tool_use"):
                calls.append(line.split()[2])
        answer = ticket(model, label, ask, log)
        rows.append((label.split(" (")[0], " → ".join(calls) or "none", ", ".join(AUDIT_LOG) or "none",
                     f"{model.calls} calls, {model.usage.prompt:,} in / {model.usage.output_tokens:,} out", answer))
        print("\n" + "-" * 60 + "\n")
    print("Side by side (the local model's run varies from run to run):\n")
    for name, *cells in zip(("model", "tools", "refunds", "tokens", "answer"), *rows):
        print(f"  {name:<8}  " + "\n            ".join(cells))


def main() -> None:
    load_dotenv(Path(__file__).resolve().parents[2] / ".env")
    flags = {a for a in sys.argv[1:] if a in FLAGS}
    ask = " ".join(a for a in sys.argv[1:] if a not in FLAGS) or DEFAULT_ASK

    if "--tools" in flags:
        return tool_design.show()
    if "--cache" in flags:
        return caching()
    if "--compare" in flags:
        return compare(ask)
    if "--live" in flags:
        if not os.environ.get("ANTHROPIC_API_KEY"):
            print("✗ --live needs ANTHROPIC_API_KEY (put it in .env at the repo root)")
            sys.exit(1)
        ticket(ClaudeModel(), "Claude (live)", ask)
    elif "--local" in flags:
        need_local()
        ticket(local_model.LocalModel(), f"{local_model.MODEL} (local, real; varies from run to run)", ask)
    else:
        ticket(ScriptedModel(), STAND_IN, ask)


def caching() -> None:
    model = ScriptedModel()
    AUDIT_LOG.clear()
    run(model, DEFAULT_ASK, TOOLS, lambda *_: True, log=lambda _line: None)
    print("The refund ticket, call by call, at Sonnet 5.5 prices (token counts estimated from the stand-in)\n")
    print("Our prompt as it is: system prompt, three tools, the conversation so far")
    cost.caching_table(model.per_call)
    print(f"  Under {cost.MIN_CACHEABLE} tokens nothing caches, so caching changes nothing here.\n")
    print(f"The same ticket with a {cost.HANDBOOK_TOKENS:,}-token support handbook in the system prompt")
    before, after = cost.caching_table(cost.plus_handbook(model.per_call))
    print(f"  Caching saves {1 - after / before:.0%} of this ticket. Each call re-reads the last one's prompt at "
          f"a twentieth of the price.")
    print(f"  At 400 tickets a week: ${before * 400:.2f} without caching, ${after * 400:.2f} with it.")


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    main()
