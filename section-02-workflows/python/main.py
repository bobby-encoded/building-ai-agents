import asyncio
import os
import sys
from pathlib import Path

import desk
import patterns
from llm import ClaudeLlm, OfflineLlm


def load_dotenv(path: Path) -> None:
    if path.exists():
        for line in path.read_text().splitlines():
            key, _, value = line.strip().partition("=")
            if value and not key.startswith("#") and key not in os.environ:
                os.environ[key] = value


def log(label: str, text: str) -> None:
    lines = text.splitlines() or [""]
    print(f"  {label:<10} {lines[0]}")
    for line in lines[1:]:
        print(f"  {'':<10} {line}")


def calls_summary(llm, since: int) -> str:
    calls = llm.calls[since:]
    fast = sum(c.tier == "fast" for c in calls)
    return f"{len(calls)} model calls ({fast} fast, {len(calls) - fast} smart)"


async def run(name: str, llm) -> None:
    start = len(llm.calls)
    if name == "chain":
        print("== 2.1 Prompt chaining: extract -> gate -> draft -> gate")
        for ticket in (desk.DAMAGED, desk.NO_ORDER):
            print(f"  {'ticket':<10} {ticket}")
            log("answer", await patterns.chain(llm, ticket, log))
    elif name == "route":
        print("== 2.2 Routing: classify on the fast model, answer on the right tier")
        for ticket in desk.TICKETS:
            print(f"  {'ticket':<10} {ticket}")
            await patterns.route(llm, ticket, log)
    elif name == "parallel":
        print("== 2.3a Parallelization, sectioning: guardrail and answer at the same time")
        for ticket in (desk.TICKETS[2], desk.CARD_IN_TICKET):
            print(f"  {'ticket':<10} {ticket}")
            await patterns.sectioning(llm, ticket, log)
        print("== 2.3b Parallelization, voting: three votes, majority wins")
        print(f"  {'ticket':<10} {desk.OUTAGE}")
        await patterns.vote(llm, desk.OUTAGE, log)
    elif name == "orchestrate":
        print("== 2.4 Orchestrator-workers: the model plans, code runs the workers in parallel")
        print(f"  {'request':<10} {desk.RELEASE_REQUEST}")
        await patterns.orchestrate(llm, desk.RELEASE_REQUEST, log)
    elif name == "evaluate":
        print("== 2.5 Evaluator-optimizer: writer and judge, at most 3 rounds")
        print(f"  {'ticket':<10} {desk.REFUND_COMPLAINT}")
        await patterns.evaluate_optimize(llm, desk.REFUND_COMPLAINT, log)
    else:
        raise SystemExit(f"unknown pattern '{name}'")
    print(f"  {'cost':<10} {calls_summary(llm, start)}\n")


async def main() -> None:
    load_dotenv(Path(__file__).resolve().parents[2] / ".env")
    live = "--live" in sys.argv
    if live and not os.environ.get("ANTHROPIC_API_KEY"):
        print("✗ --live needs ANTHROPIC_API_KEY (put it in .env at the repo root)")
        sys.exit(1)
    names = [a for a in sys.argv[1:] if a != "--live"] or ["chain", "route", "parallel", "orchestrate", "evaluate"]
    llm = ClaudeLlm() if live else OfflineLlm()
    print(f"Model: {'Claude (live)' if live else 'offline stand-in (rules, not a real model)'}\n")
    for name in names:
        await run(name, llm)


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    asyncio.run(main())
