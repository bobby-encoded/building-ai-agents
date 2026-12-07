from __future__ import annotations

from opentelemetry.sdk.trace import ReadableSpan, Span, SpanProcessor

SHOWN = {
    "invoke_agent": ["app.customer", "gen_ai.agent.version", "app.kill_switch"],
    "chat": ["gen_ai.usage.input_tokens", "gen_ai.usage.output_tokens"],
    "execute_tool": ["gen_ai.tool.call.arguments", "gen_ai.tool.call.result", "error.type"],
}


class Collect(SpanProcessor):

    def __init__(self) -> None:
        self.spans: list[Span] = []

    def on_start(self, span: Span, parent_context=None) -> None:
        self.spans.append(span)


def cut(text: str, width: int = 70) -> str:
    return text if len(text) <= width else text[:width - 3] + "..."


def tree(spans: list[ReadableSpan]) -> list[str]:
    lines, depth = [], {}
    for span in spans:
        parent = span.parent.span_id if span.parent else None
        depth[span.context.span_id] = d = depth.get(parent, -1) + 1
        keys = [k for k in SHOWN[span.name.split(" ")[0]] if k in span.attributes]
        cells = [cut(f"{k}={span.attributes[k]}") for k in keys] or [""]
        lines.append(f"  {'  ' * d + span.name:<34}{cells[0]}".rstrip())
        lines += [f"  {'':<34}{c}" for c in cells[1:]]
    return lines
