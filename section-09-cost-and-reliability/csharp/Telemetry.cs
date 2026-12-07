using System.Diagnostics;
using System.Text.RegularExpressions;
using OpenTelemetry;
using OpenTelemetry.Trace;

namespace LlmGateway;

public static partial class Telemetry
{
    public static readonly ActivitySource Source = new("LlmGateway");

    private static TracerProvider? provider;

    public static void SetupConsole()
    {
        provider ??= Sdk.CreateTracerProviderBuilder()
            .AddSource(Source.Name)
            .AddProcessor(new SimpleActivityExportProcessor(new OneLineExporter()))
            .Build();
    }

    public static Activity? GatewaySpan(string tenant, string route)
    {
        Activity? span = Source.StartActivity("llm_gateway.request", ActivityKind.Internal);
        span?.SetTag("app.tenant.id", tenant);
        span?.SetTag("app.route.decision", route);
        return span;
    }

    public static Activity? ClientSpan(string model, int maxTokens)
    {
        Activity? span = Source.StartActivity($"chat {model}", ActivityKind.Client);
        span?.SetTag("gen_ai.operation.name", "chat");
        span?.SetTag("gen_ai.provider.name", "anthropic");
        span?.SetTag("gen_ai.request.model", model);
        span?.SetTag("gen_ai.request.max_tokens", maxTokens);
        return span;
    }

    public static void RecordResult(Activity? span, LlmResult result)
    {
        span?.SetTag("gen_ai.response.model", result.Model);
        span?.SetTag("gen_ai.response.id", result.ResponseId);
        span?.SetTag("gen_ai.response.finish_reasons", new[] { result.StopReason });
        span?.SetTag("gen_ai.usage.input_tokens", result.Usage.TotalInput);
        span?.SetTag("gen_ai.usage.output_tokens", result.Usage.OutputTokens);
        if (result.Usage.CacheReadTokens > 0)
        {
            span?.SetTag("gen_ai.usage.cache_read.input_tokens", result.Usage.CacheReadTokens);
        }

        if (result.Usage.CacheWriteTokens > 0)
        {
            span?.SetTag("gen_ai.usage.cache_write.input_tokens", result.Usage.CacheWriteTokens);
        }
    }

    public static void RecordCost(Activity? span, LlmResult result)
    {
        span?.SetTag("app.cost.usd", Math.Round(Pricing.CostUsd(result.Model, result.Usage), 6));
    }

    public static string Redact(string text)
    {
        text = Email().Replace(text, "[email]");
        text = Card().Replace(text, "[card]");
        return Phone().Replace(text, "[phone]");
    }

    public static List<string> PersonalData(string text)
    {
        var found = new List<string>();
        foreach ((string kind, Regex pattern) in new[] { ("email", Email()), ("card", Card()), ("phone", Phone()) })
        {
            if (pattern.IsMatch(text))
            {
                found.Add(kind);
                text = pattern.Replace(text, $"[{kind}]");
            }
        }

        return found;
    }

    [GeneratedRegex(@"[\w.+-]+@[\w-]+\.[\w.]+")]
    private static partial Regex Email();

    [GeneratedRegex(@"\b(?:\d[ -]?){13,16}\b")]
    private static partial Regex Card();

    [GeneratedRegex(@"\+?\d[\d ()-]{8,}\d")]
    private static partial Regex Phone();

    private sealed class OneLineExporter : BaseExporter<Activity>
    {
        public override ExportResult Export(in Batch<Activity> batch)
        {
            foreach (Activity activity in batch)
            {
                string tags = string.Join(", ", activity.TagObjects.Select(t => $"{t.Key}={Format(t.Value)}"));
                Console.WriteLine($"  [span] {activity.DisplayName} ({activity.Kind}, {activity.Duration.TotalMilliseconds:F1} ms) {tags}");
            }

            return ExportResult.Success;
        }

        private static string Format(object? value)
        {
            return value is string[] items ? $"[{string.Join(",", items)}]" : value?.ToString() ?? "";
        }
    }
}
