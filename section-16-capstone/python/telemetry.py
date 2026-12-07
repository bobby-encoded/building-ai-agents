from __future__ import annotations

import atexit
import json
import os
from contextlib import contextmanager

from opentelemetry import trace
from opentelemetry.context import Context
from opentelemetry.trace import NoOpTracer, SpanKind, Status, StatusCode
from opentelemetry.trace.propagation.tracecontext import TraceContextTextMapPropagator

SOURCE = "ladle-loom.desk"
RESULT_CHARS = 300
_provider = None


def tracer() -> trace.Tracer:
    global _provider
    if not os.environ.get("OTEL_EXPORTER_OTLP_ENDPOINT"):
        return NoOpTracer()
    if _provider is None:
        from opentelemetry.exporter.otlp.proto.http.trace_exporter import OTLPSpanExporter
        from opentelemetry.sdk.resources import Resource
        from opentelemetry.sdk.trace import TracerProvider
        from opentelemetry.sdk.trace.export import BatchSpanProcessor

        service = os.environ.get("OTEL_SERVICE_NAME") or "support-desk-py"
        _provider = TracerProvider(resource=Resource.create({"service.name": service}))
        _provider.add_span_processor(BatchSpanProcessor(OTLPSpanExporter()))
        atexit.register(_provider.shutdown)
    return _provider.get_tracer(SOURCE)


def traceparent(span: trace.Span) -> str:
    carrier: dict[str, str] = {}
    TraceContextTextMapPropagator().inject(carrier, trace.set_span_in_context(span))
    return carrier.get("traceparent", "")


def parent(traceparent_value: str = "") -> Context:
    return TraceContextTextMapPropagator().extract({"traceparent": traceparent_value}) if traceparent_value else Context()


@contextmanager
def chat(tracer_: trace.Tracer, model):
    """A CLIENT span around one model call. The caller records the step with chat_done()."""
    name = getattr(model, "name", "?")
    with tracer_.start_as_current_span(f"chat {name}", kind=SpanKind.CLIENT, attributes={
            "gen_ai.operation.name": "chat", "gen_ai.provider.name": getattr(model, "provider", "unknown"),
            "gen_ai.request.model": name}) as span:
        yield span


def chat_done(span: trace.Span, step) -> None:
    span.set_attributes({"gen_ai.usage.input_tokens": step.usage.input_tokens,
                         "gen_ai.usage.output_tokens": step.usage.output_tokens,
                         "gen_ai.response.finish_reasons": [step.stop], "app.estimated": step.estimated})


def chat_failed(span: trace.Span, kind: str) -> None:
    span.set_attribute("error.type", kind)
    span.set_status(Status(StatusCode.ERROR, kind))


@contextmanager
def tool(tracer_: trace.Tracer, name: str, call_id: str, args: dict):
    with tracer_.start_as_current_span(f"execute_tool {name}", kind=SpanKind.INTERNAL, attributes={
            "gen_ai.operation.name": "execute_tool", "gen_ai.tool.name": name, "gen_ai.tool.type": "function",
            "gen_ai.tool.call.id": call_id,
            "gen_ai.tool.call.arguments": json.dumps(args, separators=(",", ":"), ensure_ascii=False)}) as span:
        yield span


def tool_done(span: trace.Span, result: str, event: dict) -> None:
    decision = event.get("decision", "")
    detail = event.get("rule") or event.get("detail") or event.get("why") or ""
    span.set_attributes({"gen_ai.tool.call.result": result[:RESULT_CHARS],
                         "app.policy.decision": f"{decision}: {detail}" if detail else decision})
