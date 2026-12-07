
using System.Diagnostics;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace LadleLoom;

public static class Telemetry
{
    public static readonly ActivitySource Source = new("ladle-loom.desk");
    const int ResultChars = 300;
    static TracerProvider? provider;

    public static bool On => Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT") is { Length: > 0 };

    public static void Start()
    {
        if (!On || provider is not null) return;
        var endpoint = Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT")!.TrimEnd('/') + "/v1/traces";
        var service = Environment.GetEnvironmentVariable("OTEL_SERVICE_NAME") is { Length: > 0 } s ? s : "support-desk-cs";
        provider = Sdk.CreateTracerProviderBuilder()
            .SetResourceBuilder(ResourceBuilder.CreateEmpty().AddService(service))
            .AddSource(Source.Name)
            .AddOtlpExporter(o => { o.Endpoint = new Uri(endpoint); o.Protocol = OtlpExportProtocol.HttpProtobuf; })
            .Build();
    }

    public static void Stop()
    {
        provider?.Dispose();
        provider = null;
    }

    public static Activity? Root(string name, ActivityContext parent = default, IEnumerable<KeyValuePair<string, object?>>? tags = null)
    {
        Activity.Current = null;
        return Source.StartActivity(name, ActivityKind.Internal, parent, tags);
    }

    public static string TraceParent(Activity? span) => span?.Id ?? "";

    public static ActivityContext Parent(string traceparent) =>
        traceparent.Length > 0 && ActivityContext.TryParse(traceparent, null, out var context) ? context : default;

    public static Activity? Chat(IModel model) =>
        Source.StartActivity($"chat {model.Name}", ActivityKind.Client, default(ActivityContext), new Dictionary<string, object?>
        {
            ["gen_ai.operation.name"] = "chat", ["gen_ai.provider.name"] = model.Provider, ["gen_ai.request.model"] = model.Name,
        });

    public static void ChatDone(Activity? span, Step step)
    {
        span?.SetTag("gen_ai.usage.input_tokens", step.Usage.InputTokens);
        span?.SetTag("gen_ai.usage.output_tokens", step.Usage.OutputTokens);
        span?.SetTag("gen_ai.response.finish_reasons", new[] { step.Stop });
        span?.SetTag("app.estimated", step.Estimated);
    }

    public static void ChatFailed(Activity? span, string kind)
    {
        span?.SetTag("error.type", kind);
        span?.SetStatus(ActivityStatusCode.Error, kind);
    }

    public static Activity? Tool(string name, string callId, Obj args) =>
        Source.StartActivity($"execute_tool {name}", ActivityKind.Internal, default(ActivityContext), new Dictionary<string, object?>
        {
            ["gen_ai.operation.name"] = "execute_tool", ["gen_ai.tool.name"] = name, ["gen_ai.tool.type"] = "function",
            ["gen_ai.tool.call.id"] = callId, ["gen_ai.tool.call.arguments"] = Json.Dumps(args),
        });

    public static void ToolDone(Activity? span, string result, Obj ev)
    {
        var decision = ev.Get("decision") as string ?? "";
        var detail = new[] { "rule", "detail", "why" }.Select(k => ev.Get(k) as string ?? "").FirstOrDefault(d => d.Length > 0) ?? "";
        span?.SetTag("gen_ai.tool.call.result", result.Length > ResultChars ? result[..ResultChars] : result);
        span?.SetTag("app.policy.decision", detail.Length > 0 ? $"{decision}: {detail}" : decision);
    }
}
