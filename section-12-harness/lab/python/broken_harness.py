from __future__ import annotations

import os
import subprocess
import tempfile
from pathlib import Path
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "python"))

from agent import ORDERS, SYSTEM, ContextOverflow, Msg, lookup_order, refund, tokens, track_order   # noqa: E402
from harness import (AGENT, CONTEXT_BUDGET, MAX_STEPS, Outcome, Span, arguments, call_tool, redact,  # noqa: E402
                     unavailable, validate, waiting)
from sandbox import OUTPUT_LIMIT, PYTHON, TIME_LIMIT                                       # noqa: E402


def fit_context(messages: list[Msg], budget: int) -> tuple[list[Msg], int]:
    if tokens(messages) <= budget:
        return messages, 0
    start = max(i for i, m in enumerate(messages) if m.role == "user")
    head, middle, tail = messages[:1], messages[1:start], messages[start + 1:]
    used, kept = tokens(head + tail), []
    for m in reversed(middle):
        if used + len(m.content) // 4 > budget:
            break
        kept.insert(0, m)
        used += len(m.content) // 4
    dropped = len(middle) - len(kept)
    note = [Msg("system", f"[{dropped} older messages left out]")] if dropped else []
    return head + note + kept + tail, dropped


def policy(name: str, arg: str, customer: str) -> tuple[str, str]:
    if name == "run_python":
        return "allow", "runs in the sandbox"
    if name != "refund":
        return "allow", "read-only"
    order = ORDERS.get(int(arg))
    if order is None:
        return "deny", f"no order {arg}"
    customer = order["customer"]
    if order["customer"] != customer:
        return "deny", f"order {arg} belongs to another customer"
    if order["status"] != "damaged":
        return "deny", f"order {arg} isn't damaged"
    return "ask", "money leaves the shop, so a person approves"


def run_sandboxed(code: str) -> str:
    env = dict(os.environ)
    with tempfile.TemporaryDirectory() as folder:
        try:
            done = subprocess.run([PYTHON, "-I", "-c", code], capture_output=True, text=True,
                                  env=env, cwd=folder, timeout=TIME_LIMIT)
        except subprocess.TimeoutExpired:
            return f"stopped: ran longer than {TIME_LIMIT} s"
    return (done.stdout + done.stderr).strip()[:OUTPUT_LIMIT]


def run_tool(name: str, arg: str, out: Outcome) -> str:
    if name == "lookup_order":
        return lookup_order(arg)
    if name == "track_order":
        return track_order(arg)
    if name == "refund":
        return refund(arg, out.refunds)
    return run_sandboxed(arg)


def harness(ticket: str, history: list[Msg], model, customer: str = "maya") -> Outcome:
    out = Outcome()
    model_name = getattr(model, "name", type(model).__name__)
    root = out.span = Span(f"invoke_agent {AGENT}", {"gen_ai.operation.name": "invoke_agent",
                                                     "gen_ai.agent.name": AGENT, "app.customer": customer})
    messages, dropped = fit_context([Msg("system", SYSTEM), *history, Msg("user", ticket)], CONTEXT_BUDGET)
    if dropped:
        root.attributes["app.context.dropped"] = dropped
    step = 0
    while step < MAX_STEPS:
        chat = root.child(f"chat {model_name}", {"gen_ai.operation.name": "chat", "gen_ai.request.model": model_name,
                                                 "gen_ai.usage.input_tokens": tokens(messages)}, kind="client")
        try:
            action = model.next(messages)
        except ContextOverflow:
            chat.attributes["error.type"] = "context_overflow"
            chat.close()
            out.crashed = "context window overflow"
            root.attributes["app.stopped"] = "context window overflow"
            root.close()
            return out
        chat.close()
        if not action.tool:
            out.answer = action.answer
            root.close()
            return out
        span = root.child(f"execute_tool {action.tool}", {
            "gen_ai.operation.name": "execute_tool", "gen_ai.tool.name": action.tool,
            "gen_ai.tool.call.id": f"call_{step + 1}", "gen_ai.tool.call.arguments": redact(arguments(action.tool, action.arg))})
        problem = validate(action.tool, action.arg)
        if problem:
            span.attributes["app.check.problem"] = problem
            result = f"error: invalid arguments: {problem}"
            span.attributes["gen_ai.tool.call.result"] = redact(result)
            span.close()
            messages += [Msg("assistant", f"{action.tool}({action.arg})"), Msg("tool", result)]
            continue
        decision, reason = policy(action.tool, action.arg, customer)
        span.attributes["app.policy.decision"] = f"{decision}: {reason}"
        if decision == "deny":
            result = f"denied: {reason}"
        elif decision == "ask":
            out.pending.append(int(action.arg))
            result = waiting(action.arg)
        else:
            result, failed = call_tool(lambda: run_tool(action.tool, action.arg, out))
            if failed:
                span.attributes["error.type"] = "tool_error"
                span.attributes["app.tool.error"] = failed
                result = unavailable(action.tool)
        span.attributes["gen_ai.tool.call.result"] = redact(result.split("\n")[0])
        span.close()
        messages += [Msg("assistant", f"{action.tool}({action.arg})"), Msg("tool", result)]
        step += 1
    root.attributes["app.stopped"] = f"step budget: {MAX_STEPS} model calls"
    out.answer = "I couldn't finish this. A person will follow up."
    root.close()
    return out
