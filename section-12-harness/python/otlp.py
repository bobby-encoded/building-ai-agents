from __future__ import annotations

import logging
import os
from collections.abc import Sequence

from opentelemetry import trace
from opentelemetry.exporter.otlp.proto.http.trace_exporter import OTLPSpanExporter
from opentelemetry.sdk.resources import Resource
from opentelemetry.sdk.trace import ReadableSpan, TracerProvider
from opentelemetry.sdk.trace.export import BatchSpanProcessor, SpanExporter, SpanExportResult
from opentelemetry.trace import SpanKind

from harness import Span


class Counted(SpanExporter):

    def __init__(self, inner: SpanExporter) -> None:
        self.inner, self.sent, self.failed = inner, 0, 0

    def export(self, spans: Sequence[ReadableSpan]) -> SpanExportResult:
        result = self.inner.export(spans)
        if result == SpanExportResult.SUCCESS:
            self.sent += len(spans)
        else:
            self.failed += len(spans)
        return result

    def shutdown(self) -> None:
        self.inner.shutdown()

    def force_flush(self, timeout_millis: int = 30_000) -> bool:
        return self.inner.force_flush(timeout_millis)


def endpoint() -> str:
    return (os.environ.get("OTEL_EXPORTER_OTLP_ENDPOINT") or "http://localhost:4318").rstrip("/") + "/v1/traces"


def send(tracer: trace.Tracer, span: Span, parent: trace.Span | None) -> None:
    kind = SpanKind.CLIENT if span.kind == "client" else SpanKind.INTERNAL
    context = trace.set_span_in_context(parent) if parent else None
    real = tracer.start_span(span.name, context=context, kind=kind, attributes=span.attributes, start_time=span.start)
    for child in span.children:
        send(tracer, child, real)
    real.end(end_time=span.end or span.start)


def export(runs: list[Span]) -> str:
    logging.getLogger("opentelemetry").setLevel(logging.CRITICAL)
    service = os.environ.get("OTEL_SERVICE_NAME") or "desk-py"
    exporter = Counted(OTLPSpanExporter(endpoint=endpoint(), timeout=5))
    provider = TracerProvider(resource=Resource.create({"service.name": service}))
    provider.add_span_processor(BatchSpanProcessor(exporter))
    tracer = provider.get_tracer("ladle-and-loom.desk")
    for root in runs:
        send(tracer, root, None)
    provider.shutdown()
    if exporter.failed or not exporter.sent:
        return (f"OTLP: the viewer at {endpoint()} didn't accept the spans. Is it running? "
                "(docker run ... aspire/dashboard, see the README)")
    return f"OTLP: sent {exporter.sent} spans in {len(runs)} traces to {endpoint()} as service {service}"
