from __future__ import annotations

from dataclasses import dataclass, field

import telemetry
from config import BUDGET
from models import ModelUnavailable, Step, price
from tools import SPECS, Toolbox


@dataclass
class Turn:
    text: str = ""
    handoff: str = ""
    steps: list[Step] = field(default_factory=list)
    messages: list[dict] = field(default_factory=list)


def model_event(step: Step) -> dict:
    u = step.usage
    return {"type": "model", "model": step.model, "input_tokens": u.input_tokens, "output_tokens": u.output_tokens,
            "cache_read": u.cache_read, "cache_write": u.cache_write, "seconds": round(step.seconds, 3),
            "estimated": step.estimated, "stop": step.stop, "tool_calls": [c.name for c in step.calls]}


def run(model, system: str, messages: list[dict], toolbox: Toolbox, spent: float = 0.0) -> Turn:
    turn = Turn(messages=list(messages))
    for _ in range(BUDGET["max_model_calls"]):
        if spent > BUDGET["max_cost_per_ticket_usd"]:
            turn.handoff = f"cost ceiling: ${spent:.4f} spent on this ticket"
            return turn
        with telemetry.chat(toolbox.tracer, model) as span:
            try:
                step = model.next(system, turn.messages, [s for s in SPECS if s.name in toolbox.allowed])
            except ModelUnavailable as e:
                telemetry.chat_failed(span, e.kind)
                turn.handoff = f"model unavailable: {e.kind}"
                toolbox.events.append({"type": "model_error", "model": getattr(model, "name", "?"), "kind": e.kind})
                return turn
            telemetry.chat_done(span, step)
        turn.steps.append(step)
        spent += price(step.model, step.usage)
        toolbox.events.append(model_event(step))
        if step.calls:
            turn.messages.append({"role": "assistant", "text": step.text, "calls": step.calls, "raw": step.raw})
            results = []
            for call in step.calls:
                content, is_error = toolbox.call(call.name, call.args, call.id)
                results.append({"id": call.id, "content": content, "is_error": is_error})
            turn.messages.append({"role": "tool", "results": results})
            continue
        if step.stop == "end_turn":
            turn.text = step.text
            turn.messages.append({"role": "assistant", "text": step.text, "calls": [], "raw": step.raw})
            return turn
        turn.handoff = f"model stopped: {step.stop}"
        return turn
    turn.handoff = f"step budget: {BUDGET['max_model_calls']} model calls"
    return turn
