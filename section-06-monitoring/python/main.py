"""Section 6 · Watching the agent after release.

    uv run main.py trace             # two tickets, each printed as its tree of spans
    uv run main.py trace --bug       # the same, with a planted caching bug only the trace shows
    uv run main.py trace --otlp      # also send the spans to a trace viewer (the Aspire dashboard on :4318)
    uv run main.py trace --local     # a real model on your machine (Ollama, free); --live for Claude
    uv run main.py report            # the daily report over 40 tickets
    uv run main.py release           # gate, shadow and canary: v2 replaces v1, then v3 tries to replace v2
    uv run main.py ab                # an A/B test of v1 against v2
    DESK_KILL_SWITCH=1 uv run main.py report    # the off switch: every ticket goes to a person
"""

from __future__ import annotations

import os
import sys
from pathlib import Path

from opentelemetry.sdk.trace import TracerProvider

import release
from desk import SOURCE, TOOLS, Version, run_ticket, with_cached_lookup
from report import report
from traces import Collect, tree

TRACE_TICKETS = [("maya", "Order 3141 arrived cracked, can I get a refund?"), ("leo", "Where is order 2718?")]


def load_dotenv(path: Path) -> None:
    if path.exists():
        for line in path.read_text().splitlines():
            key, _, value = line.strip().partition("=")
            if value and not key.startswith("#") and key not in os.environ:
                os.environ[key] = value


def pick_model():
    if "--local" in sys.argv:
        from local_model import LocalModel
        return LocalModel()
    if "--live" in sys.argv:
        from models import ClaudeModel
        return ClaudeModel()
    return Version("v2")


def trace_demo() -> None:
    provider, collect = TracerProvider(), Collect()
    provider.add_span_processor(collect)
    if "--otlp" in sys.argv:
        from opentelemetry.exporter.otlp.proto.http.trace_exporter import OTLPSpanExporter
        from opentelemetry.sdk.resources import Resource
        from opentelemetry.sdk.trace.export import BatchSpanProcessor
        provider = TracerProvider(resource=Resource.create({"service.name": "desk-py"}))
        provider.add_span_processor(collect)
        provider.add_span_processor(BatchSpanProcessor(OTLPSpanExporter()))
    tracer = provider.get_tracer(SOURCE)
    tools = with_cached_lookup(TOOLS) if "--bug" in sys.argv else TOOLS
    model = pick_model()
    for customer, ask in TRACE_TICKETS:
        collect.spans.clear()
        done = run_ticket(model, ask, customer, "v2", tools, tracer)
        print(f"{customer}: {ask}\n")
        print("\n".join(tree(collect.spans)))
        print(f"\n  reply: {done.answer}\n")
    provider.shutdown()
    if "--otlp" in sys.argv:
        print("Sent to the trace viewer (open the Aspire dashboard's Traces page).")


def main() -> None:
    sys.stdout.reconfigure(encoding="utf-8")
    load_dotenv(Path(__file__).resolve().parents[2] / ".env")
    command = next((a for a in sys.argv[1:] if not a.startswith("--")), "trace")
    if command == "trace":
        trace_demo()
    elif command == "report":
        tickets = [run_ticket(Version("v2"), release.TRAFFIC[i % len(release.TRAFFIC)], c, "v2")
                   for i, c in enumerate(release.CUSTOMERS)]
        print("Daily report (cost and time are estimates on the offline stand-in)\n")
        print("\n".join(report(tickets)))
    elif command == "release":
        for live, candidate in (("v1", "v2"), ("v2", "v3")):
            failed = release.gate(candidate)
            print(f"{candidate} replaces {live}?")
            print(f"  gate     {len(release.GOLDEN) - len(failed)} of {len(release.GOLDEN)} golden cases pass"
                  + (f" (fails: {', '.join(failed)})" if failed else ""))
            if failed:
                print("  → stop: fix it before it meets a customer\n")
                continue
            differ, total, dropped = release.shadow(live, candidate)
            print(f"  shadow   {differ} of {total} answers differ; {len(dropped)} refund{'' if len(dropped) == 1 else 's'} dropped (a dry run)")
            base, test, why = release.canary(live, candidate)
            print(f"  canary   {test.tickets} of {len(release.CUSTOMERS)} customers on {candidate}: "
                  f"handed to a person {base.handed}/{base.tickets} → {test.handed}/{test.tickets}; "
                  f"calls per ticket {base.per_ticket()} → {test.per_ticket()}")
            print(f"  → roll back to {live}: {why}\n" if why else f"  → promote {candidate}\n")
    elif command == "ab":
        print("A/B test, v1 against v2, 200 customers\n")
        print("\n".join(release.ab("v1", "v2")))
    else:
        print(__doc__)


if __name__ == "__main__":
    main()
