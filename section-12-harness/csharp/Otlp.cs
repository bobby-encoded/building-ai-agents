
using System.Diagnostics;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace AgentHarness;

class Counted(OtlpExporterOptions options) : OtlpTraceExporter(options)
{
    public int Sent, Failed;

    public override ExportResult Export(in Batch<Activity> batch)
    {
        var result = base.Export(batch);
        if (result == ExportResult.Success) Sent += (int)batch.Count; else Failed += (int)batch.Count;
        return result;
    }
}

public static class Otlp
{
    static readonly ActivitySource Source = new("ladle-and-loom.desk");

    public static string Endpoint() =>
        (Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT") is { Length: > 0 } e ? e : "http://localhost:4318").TrimEnd('/') + "/v1/traces";

    static void Send(Span span, ActivityContext parent)
    {
        var kind = span.Kind == "client" ? ActivityKind.Client : ActivityKind.Internal;
        var tags = span.Attributes.Select(a => new KeyValuePair<string, object?>(a.Key, a.Value));
        using var real = Source.StartActivity(span.Name, kind, parent, tags, startTime: span.Start);
        if (real is null) return;
        foreach (var child in span.Children) Send(child, real.Context);
        real.SetEndTime((span.End == default ? span.Start : span.End).UtcDateTime);
    }

    public static string Export(List<Span> runs)
    {
        var service = Environment.GetEnvironmentVariable("OTEL_SERVICE_NAME") is { Length: > 0 } s ? s : "desk-cs";
        var exporter = new Counted(new OtlpExporterOptions
        {
            Endpoint = new Uri(Endpoint()), Protocol = OtlpExportProtocol.HttpProtobuf, TimeoutMilliseconds = 5000,
        });
        using (var provider = Sdk.CreateTracerProviderBuilder()
                   .SetResourceBuilder(ResourceBuilder.CreateEmpty().AddService(service))
                   .AddSource(Source.Name)
                   .AddProcessor(new BatchActivityExportProcessor(exporter))
                   .Build())
        {
            foreach (var root in runs) Send(root, default);
        }
        if (exporter.Failed > 0 || exporter.Sent == 0)
            return $"OTLP: the viewer at {Endpoint()} didn't accept the spans. Is it running? (docker run ... aspire/dashboard, see the README)";
        return $"OTLP: sent {exporter.Sent} spans in {runs.Count} traces to {Endpoint()} as service {service}";
    }
}
