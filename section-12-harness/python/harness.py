from __future__ import annotations

import json
import re
import threading
import time
from dataclasses import dataclass, field
from typing import Callable

from agent import (ORDERS, SYSTEM, TOOLS, UNAVAILABLE, Action, ContextOverflow, Msg, ScriptedModel, lookup_order,
                   refund, tokens, track_order)
from sandbox import run_bare, run_sandboxed

MAX_STEPS = 6
TOOL_TIMEOUT = 10.0
CONTEXT_BUDGET = 3000
MAX_TURNS = 6
AGENT = "desk"



@dataclass
class Span:
    """One step of a run, named the way OpenTelemetry's GenAI conventions name it (9.6 used the same names):
    invoke_agent for the run, chat for a model call, execute_tool for a tool call. Plain data, so the harness needs no
    tracing library; telemetry.py sends the same tree to a viewer."""
    name: str
    attributes: dict[str, str | int] = field(default_factory=dict)
    kind: str = "internal"
    start: int = field(default_factory=time.time_ns)
    end: int = 0
    children: list[Span] = field(default_factory=list)

    def child(self, name: str, attributes: dict[str, str | int], kind: str = "internal") -> Span:
        span = Span(name, attributes, kind)
        self.children.append(span)
        return span

    def close(self) -> None:
        self.end = time.time_ns()


_EMAIL = re.compile(r"[\w.+-]+@[\w-]+\.[\w.]+")
_CARD = re.compile(r"\b(?:\d[ -]?){13,16}\b")
_PHONE = re.compile(r"\+?\d[\d ()-]{8,}\d")


def redact(text: str) -> str:
    return _PHONE.sub("[phone]", _CARD.sub("[card]", _EMAIL.sub("[email]", text)))


def arguments(tool: str, arg: str) -> str:
    return json.dumps({"code" if tool == "run_python" else "order_id": arg})


HIDDEN = {"gen_ai.operation.name", "gen_ai.agent.name", "gen_ai.request.model", "gen_ai.tool.name",
          "gen_ai.tool.call.id"}


def tree(span: Span, indent: str = "") -> list[str]:
    shown = [f"{key}={value}" for key, value in span.attributes.items() if key not in HIDDEN]
    lines = [f"{indent}{span.name:<{34 - len(indent)}} {shown[0] if shown else ''}".rstrip()]
    lines += [f"{'':<34} {item}" for item in shown[1:]]
    for child in span.children:
        lines += tree(child, indent + "  ")
    return lines


@dataclass
class Outcome:
    answer: str = ""
    crashed: str = ""
    refunds: list[int] = field(default_factory=list)
    pending: list[int] = field(default_factory=list)
    trace: list[str] = field(default_factory=list)
    span: Span | None = None


def run_tool(name: str, arg: str, out: Outcome, sandboxed: bool) -> str:
    if name == "lookup_order":
        return lookup_order(arg)
    if name == "track_order":
        return track_order(arg)
    if name == "refund":
        return refund(arg, out.refunds)
    return run_sandboxed(arg) if sandboxed else run_bare(arg)


def unavailable(tool: str) -> str:
    return f"error: {tool} {UNAVAILABLE}. Retry once at most, then tell the customer what you couldn't check " \
           "and that a person will follow up."


def waiting(arg: str) -> str:
    return f"waiting for approval: a person will review the ${ORDERS[int(arg)]['total']:.2f} refund for order {arg}."



def bare_loop(ticket: str, history: list[Msg], model: ScriptedModel, customer: str = "maya") -> Outcome:
    out = Outcome()
    messages = [Msg("system", SYSTEM), *history, Msg("user", ticket)]
    while True:
        try:
            action = model.next(messages)
        except ContextOverflow:
            out.crashed = "context window overflow"
            return out
        if not action.tool:
            out.answer = action.answer
            return out
        messages.append(Msg("assistant", f"{action.tool}({action.arg})"))
        try:
            messages.append(Msg("tool", run_tool(action.tool, action.arg, out, sandboxed=False)))
        except Exception:
            out.crashed = "a tool raised an error"
            return out



def section1_loop(ticket: str, history: list[Msg], model: ScriptedModel, customer: str = "maya") -> Outcome:
    out = Outcome()
    messages = [Msg("system", SYSTEM), *history, Msg("user", ticket)]
    for _ in range(MAX_TURNS):
        try:
            action = model.next(messages)
        except ContextOverflow:
            out.crashed = "context window overflow"
            return out
        if not action.tool:
            out.answer = action.answer
            return out
        problem = validate(action.tool, action.arg)
        if problem:
            result = f"error: invalid arguments: {problem}"
        elif action.tool == "refund":
            out.pending.append(int(action.arg))
            result = waiting(action.arg)
        else:
            try:
                result = run_tool(action.tool, action.arg, out, sandboxed=False)
            except Exception:
                result = unavailable(action.tool)
        messages += [Msg("assistant", f"{action.tool}({action.arg})"), Msg("tool", result)]
    out.answer = f"Stopped after {MAX_TURNS} turns without a final answer."
    return out



def validate(name: str, arg: str) -> str:
    if name not in TOOLS:
        return f"unknown tool {name}"
    if name == "run_python":
        return "" if 0 < len(arg) <= 2000 else "code must be 1 to 2000 characters"
    if not re.fullmatch(r"\d{4}", arg):
        return f"order_id must be a 4-digit number, got '{arg}'"
    return "" if int(arg) in ORDERS else f"no order {arg}"


def policy(name: str, arg: str, customer: str) -> tuple[str, str]:
    if name == "run_python":
        return "allow", "runs in the sandbox"
    if name != "refund":
        return "allow", "read-only"
    order = ORDERS.get(int(arg))
    if order is None:
        return "deny", f"no order {arg}"
    if order["customer"] != customer:
        return "deny", f"order {arg} belongs to another customer"
    if order["status"] != "damaged":
        return "deny", f"order {arg} isn't damaged"
    return "ask", "money leaves the shop, so a person approves"


def call_tool(run: Callable[[], str], timeout: float = TOOL_TIMEOUT) -> tuple[str, str]:
    box: dict[str, str] = {}

    def work() -> None:
        try:
            box["result"] = run()
        except Exception:
            box["failed"] = "raised an error"

    thread = threading.Thread(target=work, daemon=True)
    thread.start()
    thread.join(timeout)
    if thread.is_alive():
        return "", f"timed out after {timeout:g}s"
    return box.get("result", ""), box.get("failed", "")


def fit_context(messages: list[Msg], budget: int) -> tuple[list[Msg], int]:
    start = max(i for i, m in enumerate(messages) if m.role == "user")
    head, middle, tail = messages[:1], messages[1:start], messages[start:]
    used, kept = tokens(head + tail), []
    for m in reversed(middle):
        if used + len(m.content) // 4 > budget:
            break
        kept.insert(0, m)
        used += len(m.content) // 4
    dropped = len(middle) - len(kept)
    note = [Msg("system", f"[{dropped} older messages left out]")] if dropped else []
    return head + note + kept + tail, dropped



def harness(ticket: str, history: list[Msg], model: ScriptedModel, customer: str = "maya", guard=None,
            tools: dict[str, Callable[[str], str]] | None = None) -> Outcome:
    out = Outcome()
    log = lambda kind, text: out.trace.append(f"{kind:<8} {text}")
    model_name = getattr(model, "name", type(model).__name__)
    root = out.span = Span(f"invoke_agent {AGENT}", {"gen_ai.operation.name": "invoke_agent",
                                                     "gen_ai.agent.name": AGENT, "app.customer": customer})
    messages, dropped = fit_context([Msg("system", SYSTEM), *history, Msg("user", ticket)], CONTEXT_BUDGET)
    if dropped:
        log("context", f"left out {dropped} older messages, sending {tokens(messages)} tokens")
        root.attributes["app.context.dropped"] = dropped
    for step in range(1, MAX_STEPS + 1):
        chat = root.child(f"chat {model_name}", {"gen_ai.operation.name": "chat", "gen_ai.request.model": model_name,
                                                 "gen_ai.usage.input_tokens": tokens(messages)}, kind="client")
        action: Action = model.next(messages)
        chat.close()
        if not action.tool:
            log("answer", action.answer)
            out.answer = action.answer
            root.close()
            return out
        log("model", f"{action.tool}({action.arg})")
        span = root.child(f"execute_tool {action.tool}", {
            "gen_ai.operation.name": "execute_tool", "gen_ai.tool.name": action.tool, "gen_ai.tool.call.id": f"call_{step}",
            "gen_ai.tool.call.arguments": redact(arguments(action.tool, action.arg))})
        problem = validate(action.tool, action.arg)
        if problem:
            log("check", problem)
            span.attributes["app.check.problem"] = problem
            result = f"error: invalid arguments: {problem}"
        else:
            ruled = guard(action.tool, action.arg) if guard else None
            decision, reason = ruled or policy(action.tool, action.arg, customer)
            log("guard" if ruled else "policy", f"{decision}: {reason}")
            span.attributes["app.policy.decision"] = f"{decision}: {reason}"
            if decision == "deny":
                result = f"denied: {reason}"
            elif decision == "ask":
                out.pending.append(int(action.arg))
                result = waiting(action.arg)
            else:
                own = (tools or {}).get(action.tool)
                run = (lambda: own(action.arg)) if own else (lambda: run_tool(action.tool, action.arg, out, sandboxed=True))
                result, failed = call_tool(run)
                if failed:
                    log("tool", f"{action.tool} failed: {failed}")
                    span.attributes["error.type"] = "tool_error"
                    span.attributes["app.tool.error"] = failed
                    result = unavailable(action.tool)
                else:
                    log("tool", result.split("\n")[0])
        span.attributes["gen_ai.tool.call.result"] = redact(result.split("\n")[0])
        span.close()
        messages += [Msg("assistant", f"{action.tool}({action.arg})"), Msg("tool", result)]
    log("budget", f"stopped after {MAX_STEPS} model calls; a person takes over")
    root.attributes["app.stopped"] = f"step budget: {MAX_STEPS} model calls"
    out.answer = "I couldn't finish this. A person will follow up."
    root.close()
    return out
