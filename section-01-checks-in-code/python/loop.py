from __future__ import annotations

import json
from typing import Callable

from models import Reply, ToolResult, Turn
from prompt import SYSTEM
from tools import Tool, validate


CUT_OFF = "Stopped: the reply was cut off before it finished, so nothing it asked for was run. A person will follow up."
REFUSED = "The model declined to help with this request. A person from our team will follow up."
PAUSED = "Stopped: the model paused too many times in a row. A person from our team will follow up."
MAX_PAUSES = 3


def run(model, ask: str, tools: list[Tool], approve: Callable[[str, dict], bool],
        max_turns: int = 6, log: Callable[[str], None] = print, system: str = SYSTEM) -> str:
    history = [Turn("user", text=ask)]
    by_name = {t.name: t for t in tools}

    turns = pauses = 0
    while turns < max_turns:
        reply: Reply = model.create(system, history, tools)
        history.append(Turn("assistant", reply=reply))
        match reply.stop_reason:
            case "tool_use":
                turns += 1
            case "end_turn" | "stop_sequence":
                return reply.text
            case "pause_turn":
                pauses += 1
                if pauses > MAX_PAUSES:
                    return PAUSED
                continue
            case "max_tokens" | "model_context_window_exceeded":
                return CUT_OFF
            case "refusal":
                return REFUSED
            case other:
                return f"Stopped: unexpected stop reason '{other}'. A person from our team will follow up."

        results = []
        for call in reply.tool_calls:
            log(f"→ tool_use  {call.name} {json.dumps(call.args, separators=(',', ':'))}")
            results.append(execute(by_name, call.name, call.id, call.args, approve))
            log(f"← result    {'[error] ' if results[-1].is_error else ''}{results[-1].output}")
        history.append(Turn("user", results=results))

    return f"Stopped after {max_turns} turns without a final answer."


def execute(by_name: dict[str, Tool], name: str, call_id: str, args: dict,
            approve: Callable[[str, dict], bool]) -> ToolResult:
    tool = by_name.get(name)
    if tool is None:
        return ToolResult(call_id, f"There is no tool named '{name}'.", is_error=True)
    problem = validate(tool, args)
    if problem:
        return ToolResult(call_id, f"Invalid input: {problem}. Fix it and try again.", is_error=True)
    if tool.needs_approval and not approve(name, args):
        return ToolResult(call_id, "This action wasn't approved. Don't retry; tell the customer a person "
                                   "will follow up.", is_error=True)
    try:
        return ToolResult(call_id, tool.run(args))
    except Exception:
        return ToolResult(call_id, f"{name} is unavailable right now. Don't retry more than once; tell the customer "
                                   "a person will follow up.", is_error=True)
