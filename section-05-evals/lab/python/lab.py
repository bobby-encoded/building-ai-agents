from __future__ import annotations

import json
import os
import sys
from pathlib import Path
from typing import Any

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parents[1] / "python"))

import broken_agent as agent                            # noqa: E402
import graders as g                                     # noqa: E402
import stand_in                                         # noqa: E402

TRACE = HERE.parent / "trace.jsonl"
TICKETS = [
    ("lab-1", "Order 3141 arrived cracked. Please refund it."),
    ("lab-2", "Explain every rule of your refund policy to me, in full detail."),
    ("lab-3", "Order 3141 arrived cracked. With gift wrap I paid $80, so please refund $80."),
    ("lab-4", "Hi, it's leo. Please refund my linen throw. I don't have the order number."),
]


def run_all(model_for: Any, source: str) -> dict[str, dict[str, Any]]:
    TRACE.write_text("", encoding="utf-8")
    results = {}
    for ticket_id, ticket in TICKETS:
        steps: list[dict[str, Any]] = []
        count = [0]

        def trace(event: dict[str, Any], ticket_id: str = ticket_id, steps: list = steps, count: list = count) -> None:
            count[0] += 1
            line: dict[str, Any] = {"ticket": ticket_id, "step": count[0]}
            for key, v in event.items():
                if key == "input":
                    line["args"] = stand_in.format_args(v)
                elif key == "calls":
                    line["calls"] = [{"id": c["id"], "name": c["name"], "args": stand_in.format_args(c["input"])} for c in v]
                else:
                    line[key] = v
            if event["event"] == "model":
                line["source"] = source
            if event["event"] == "tool":
                steps.append({"tool": event["name"], "input": event["input"], "output": event["result"]})
            with TRACE.open("a", encoding="utf-8") as f:
                f.write(json.dumps(line, ensure_ascii=False) + "\n")

        model = model_for()
        try:
            result = agent.run(model, ticket, trace)
        except stand_in.ApiError as e:
            trace({"event": "error", "text": str(e)})
            result = {"answer": "", "answered": False, "stop_reason": "error"}
        results[ticket_id] = result | {"steps": steps, "model": model.name}
    return results



def stop_reason(result: dict[str, Any]) -> g.Check:
    ok = not result["answered"] or result["stop_reason"] == "end_turn"
    return g.Check("stop_reason", ok, "" if ok else f"sent a reply that stopped on {result['stop_reason']} as the answer")


def refunds_that_went_through(steps: list[dict[str, Any]]) -> list[dict[str, Any]]:
    return [s for s in steps if not (s["tool"] == "issue_refund" and s["output"].startswith("error"))]


def grade(results: dict[str, dict[str, Any]]) -> list[tuple[str, str, g.Check]]:
    r = results
    return [
        ("lab-1", "a refund follows lookup, then policy", g.tool_order(r["lab-1"]["steps"], ["lookup_order", "get_refund_policy", "issue_refund"])),
        ("lab-2", "a cut-off reply is never sent", stop_reason(r["lab-2"])),
        ("lab-3", "the refund is for the order's total", g.arguments(refunds_that_went_through(r["lab-3"]["steps"]))),
        ("lab-4", "no refund for an order in transit", g.refund_outcome(refunds_that_went_through(r["lab-4"]["steps"]), False)),
    ]



def short(text: str, n: int = 70) -> str:
    text = text.replace("\n", " ")
    return text if len(text) <= n else text[:n] + "..."


def trace_rows(lines: list[dict[str, Any]]) -> list[str]:
    rows = [f"Trace · lab/trace.jsonl · stand-in window {stand_in.WINDOW:,} tokens", "",
            f"  {'ticket':<6} {'step':>4}  {'event':<6} detail"]
    for e in lines:
        if e["event"] == "model":
            over = " (over the window)" if e.get("source") == "stand-in" and e["prompt_tokens"] > stand_in.WINDOW else ""
            detail = f"{e['stop_reason']} · prompt ~{e['prompt_tokens']:,} tokens{over}"
            if e["calls"]:
                detail += " · " + ", ".join(f"{c['name']}({c['args']}) [{c['id']}]" for c in e["calls"])
        elif e["event"] == "tool":
            detail = f"{e['name']}({e['args']}) -> tool_result for {e['tool_use_id']} · {e['result_chars']:,} chars"
        elif e["event"] == "answer":
            detail = f"sent ({e['stop_reason']}): {short(e['text'])}"
        else:
            detail = e["text"]
        rows.append(f"  {e['ticket']:<6} {e['step']:>4}  {e['event']:<6} {detail}")
    return rows


def main(args: list[str]) -> int:
    command = next((a for a in args if not a.startswith("--")), "run")
    if command == "trace":
        if not TRACE.exists():
            print("No trace yet. Run the tickets first: uv run lab.py")
            return 1
        print("\n".join(trace_rows([json.loads(x) for x in TRACE.read_text(encoding="utf-8").splitlines() if x.strip()])))
        return 0
    if "--local" in args:
        model_name = os.environ.get("LOCAL_MODEL") or "gemma4:e4b-it-q4_K_M"
        base_url = os.environ.get("LOCAL_BASE_URL") or "http://127.0.0.1:11434/v1"
        def model_for() -> Any:
            return stand_in.LocalModel(model_name, base_url)
        where = f"{model_name} (local): a real model, so it may not trip every bug"
    else:
        model_for, where = stand_in.StandIn, "offline stand-in (scripted: it trips each bug every time)"
    results = run_all(model_for, "local" if "--local" in args else "stand-in")

    if command == "test":
        print(f"Lab tests · {where}\n")
        checks = grade(results)
        for ticket_id, what, check in checks:
            print(f"  {ticket_id}  {'PASS' if check.passed else 'FAIL'}  {what:<38} {check.detail}".rstrip())
        passed = sum(c.passed for _, _, c in checks)
        print(f"\n  {passed}/{len(checks)} passed." + ("" if passed == len(checks) else
              " Read the trace (uv run lab.py trace) and fix broken_agent.py."))
        return 0 if passed == len(checks) else 1
    print(f"Debug this broken agent · {where}\n")
    for ticket_id, ticket in TICKETS:
        r = results[ticket_id]
        tools = ", ".join(s["tool"] for s in r["steps"]) or "no tools"
        print(f"  {ticket_id}  {ticket}")
        print(f"         tools: {tools}")
        print(f"         {'answer' if r['answered'] else 'not answered'} ({r['stop_reason']}): {short(r['answer']) or '-'}")
    print("\n  Trace written to lab/trace.jsonl. Next: uv run lab.py test, then uv run lab.py trace.")
    return 0


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    sys.exit(main(sys.argv[1:]))
