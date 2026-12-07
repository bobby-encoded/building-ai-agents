using System.Net;
using System.Text.Json;
using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Models.Messages;

namespace LlmGateway;

public static class Models
{
    public static string Smart => EnvOr("CLAUDE_MODEL", "claude-sonnet-5-5");

    public static string Fast => EnvOr("CLAUDE_FAST_MODEL", "claude-haiku-5-5");

    public static string Fallback => EnvOr("CLAUDE_FALLBACK_MODEL", "claude-sonnet-5");

    public static string EnvOr(string name, string fallback)
    {
        return Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : fallback;
    }
}

public static class DotEnv
{
    public static void Load()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && dir.Name != "section-09-cost-and-reliability")
        {
            dir = dir.Parent;
        }

        string? path = dir?.Parent is { } root ? Path.Combine(root.FullName, ".env") : null;
        if (path is null || !File.Exists(path))
        {
            return;
        }

        foreach (string raw in File.ReadAllLines(path))
        {
            string line = raw.Trim();
            int eq = line.IndexOf('=');
            if (eq <= 0 || line.StartsWith('#'))
            {
                continue;
            }

            (string key, string value) = (line[..eq], line[(eq + 1)..]);
            if (value.Length > 0 && Environment.GetEnvironmentVariable(key) is null)
            {
                Environment.SetEnvironmentVariable(key, value);
            }
        }
    }
}

public sealed record Price(double Input, double CacheWrite, double CacheRead, double Output);

public static class Pricing
{
    public static readonly Dictionary<string, Price> Table = new()
    {
        ["claude-sonnet-5-5"] = new Price(2.00, 2.50, 0.10, 10.00),
        ["claude-haiku-5-5"] = new Price(0.10, 0.125, 0.01, 0.50),
        ["claude-opus-5-5"] = new Price(4.00, 5.00, 0.20, 20.00),
    };

    public static Price For(string model)
    {
        return Table.TryGetValue(model, out Price? price) ? price : Table["claude-sonnet-5-5"];
    }

    public static double CostUsd(string model, LlmUsage usage)
    {
        Price p = For(model);
        double total = usage.InputTokens * p.Input
            + usage.CacheWriteTokens * p.CacheWrite
            + usage.CacheReadTokens * p.CacheRead
            + usage.OutputTokens * p.Output;
        return total / 1_000_000;
    }

    public static int EstimateTokens(string text)
    {
        return Math.Max(1, text.Length / 4);
    }
}

public sealed record LlmUsage(long InputTokens, long OutputTokens, long CacheReadTokens = 0, long CacheWriteTokens = 0)
{
    public long TotalInput => InputTokens + CacheReadTokens + CacheWriteTokens;
}

public sealed record LlmResult(string Text, string Model, LlmUsage Usage, string StopReason = "end_turn", string ResponseId = "msg_offline");

public sealed class CutOffError(string message) : Exception(message);

public static class Replies
{
    public const int ShortMaxTokens = 2_000;

    public static string ReplyText(LlmResult result)
    {
        return result.StopReason switch
        {
            "end_turn" => result.Text,
            "max_tokens" => throw new CutOffError("cut off at max_tokens (raise max_tokens or lower effort)"),
            _ => throw new CutOffError($"stop_reason={(result.StopReason is { Length: > 0 } r ? r : "missing")}, not a finished answer"),
        };
    }
}

public sealed class LlmError(int status, string kind, TimeSpan? retryAfter = null) : Exception($"{status} {kind}")
{
    public int Status { get; } = status;

    public string Kind { get; } = kind;

    public TimeSpan? RetryAfter { get; } = retryAfter;

    public bool Retryable => Status is 408 or 409 or 429 or 500 or 502 or 503 or 504 or 529 || Kind == "timeout";

    public override string ToString()
    {
        return RetryAfter is null ? $"{Status} {Kind}" : $"{Status} {Kind} (retry-after {RetryAfter.Value.TotalSeconds}s)";
    }
}

public interface ITransport
{
    string Name { get; }

    LlmUsage LastStreamUsage { get; }

    string LastStopReason { get; }

    Task<LlmResult> Complete(string model, string system, string user, int maxTokens = Replies.ShortMaxTokens, bool cacheSystem = false, JsonElement? jsonSchema = null, CancellationToken ct = default);

    IAsyncEnumerable<string> Stream(string model, string system, string user, int maxTokens = Replies.ShortMaxTokens, CancellationToken ct = default);
}


public sealed class LiveTransport : ITransport
{
    private readonly AnthropicClient client = new() { MaxRetries = 0, Timeout = TimeSpan.FromSeconds(30) };

    public string Name => "live";

    public LlmUsage LastStreamUsage { get; private set; } = new(0, 0);

    public string LastStopReason { get; private set; } = "end_turn";

    public async Task<LlmResult> Complete(string model, string system, string user, int maxTokens = Replies.ShortMaxTokens, bool cacheSystem = false, JsonElement? jsonSchema = null, CancellationToken ct = default)
    {
        var systemBlock = new TextBlockParam { Text = system };
        if (cacheSystem)
        {
            systemBlock = systemBlock with { CacheControl = new CacheControlEphemeral() };
        }

        var parameters = new MessageCreateParams
        {
            Model = model,
            MaxTokens = maxTokens,
            System = new List<TextBlockParam> { systemBlock },
            Messages = [new UserMessageParam { Content = user }],
            OutputConfig = new OutputConfig { Effort = Effort.Low },
        };

        if (jsonSchema is { } schema)
        {
            var properties = schema.EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
            parameters = parameters with { OutputConfig = new OutputConfig { Effort = Effort.Low, Format = new JsonOutputFormat { Schema = properties } } };
        }

        try
        {
            Message message = await client.Messages.Create(parameters, ct);
            string text = string.Join("", message.Content.Select(b => b.TryPickText(out TextBlock? t) ? t.Text : ""));
            var usage = new LlmUsage(
                message.Usage.InputTokens,
                message.Usage.OutputTokens,
                message.Usage.CacheReadInputTokens ?? 0,
                message.Usage.CacheCreationInputTokens ?? 0);
            return new LlmResult(text, message.Model, usage, StopReasonOf(message), message.ID);
        }
        catch (AnthropicException error)
        {
            throw Normalise(error);
        }
    }

    public async IAsyncEnumerable<string> Stream(string model, string system, string user, int maxTokens = Replies.ShortMaxTokens, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        var parameters = new MessageCreateParams
        {
            Model = model,
            MaxTokens = maxTokens,
            System = system,
            Messages = [new UserMessageParam { Content = user }],
            OutputConfig = new OutputConfig { Effort = Effort.Low },
        };

        long inputTokens = 0;
        string stopReason = "";
        long outputTokens = 0;
        await foreach (RawMessageStreamEvent evt in client.Messages.CreateStreaming(parameters, ct))
        {
            if (evt.TryPickStart(out RawMessageStartEvent? start))
            {
                inputTokens = start.Message.Usage.InputTokens;
            }
            else if (evt.TryPickContentBlockDelta(out RawContentBlockDeltaEvent? delta) && delta.Delta.TryPickText(out TextDelta? text))
            {
                yield return text.Text;
            }
            else if (evt.TryPickDelta(out RawMessageDeltaEvent? end))
            {
                outputTokens = end.Usage.OutputTokens;
                stopReason = end.Delta.StopReason?.Raw() ?? stopReason;
            }
        }

        LastStreamUsage = new LlmUsage(inputTokens, outputTokens);
        LastStopReason = stopReason;
    }

    private static string StopReasonOf(Message message)
    {
        return message.StopReason?.Raw() ?? "";
    }

    private static LlmError Normalise(AnthropicException error)
    {
        return error switch
        {
            AnthropicApiException api => new LlmError((int)api.StatusCode, (int)api.StatusCode == 529 ? "overloaded_error" : api.GetType().Name),
            AnthropicIOException => new LlmError(503, "connection_error"),
            _ => new LlmError(500, error.GetType().Name),
        };
    }
}


public sealed class OfflineTransport : ITransport
{
    private readonly Dictionary<string, Queue<LlmError>> failures = new();
    private readonly HashSet<(string Model, string System)> cache = new();
    private int calls;

    public string Name => "offline";

    public LlmUsage LastStreamUsage { get; private set; } = new(0, 0);

    public string LastStopReason => "end_turn";

    public void FailNext(string model, params LlmError[] errors)
    {
        if (!failures.TryGetValue(model, out Queue<LlmError>? queue))
        {
            queue = new Queue<LlmError>();
            failures[model] = queue;
        }

        foreach (LlmError error in errors)
        {
            queue.Enqueue(error);
        }
    }

    private void MaybeFail(string model)
    {
        calls++;
        if (failures.TryGetValue(model, out Queue<LlmError>? queue) && queue.Count > 0)
        {
            throw queue.Dequeue();
        }
    }

    public Task<LlmResult> Complete(string model, string system, string user, int maxTokens = Replies.ShortMaxTokens, bool cacheSystem = false, JsonElement? jsonSchema = null, CancellationToken ct = default)
    {
        MaybeFail(model);
        int systemTokens = Pricing.EstimateTokens(system);
        var usage = new LlmUsage(systemTokens + Pricing.EstimateTokens(user), 40);
        if (cacheSystem && systemTokens >= 512)
        {
            bool hit = !cache.Add((model, system));
            usage = hit
                ? new LlmUsage(Pricing.EstimateTokens(user), 40, CacheReadTokens: systemTokens)
                : new LlmUsage(Pricing.EstimateTokens(user), 40, CacheWriteTokens: systemTokens);
        }

        (string text, string stop) = Answer(model, system, user, jsonSchema is not null);
        return Task.FromResult(new LlmResult(text, model, usage, stop, $"msg_offline_{calls}"));
    }

    public async IAsyncEnumerable<string> Stream(string model, string system, string user, int maxTokens = Replies.ShortMaxTokens, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        MaybeFail(model);
        const string reply = "Server-sent events keep one HTTP response open and push small text chunks as the model "
            + "produces them, so the user sees the first words in well under a second.";
        foreach (string word in reply.Split(' '))
        {
            await Task.Delay(30, ct);
            yield return word + " ";
        }

        LastStreamUsage = new LlmUsage(Pricing.EstimateTokens(system + user), Pricing.EstimateTokens(reply));
    }

    private static (string Text, string Stop) Answer(string model, string system, string user, bool wantsJson)
    {
        string s = system.ToLowerInvariant();
        string u = user.ToLowerInvariant();

        if (s.Contains("injection") && s.Contains("classif"))
        {
            bool suspicious = u.Contains("ignore previous instructions") || u.Contains("system prompt");
            return (JsonSerializer.Serialize(new { is_injection = suspicious, reason = suspicious ? "instruction-like text in a document" : "none" }), "end_turn");
        }

        if (s.Contains("cited_articles") && wantsJson)
        {
            bool fast = model == Models.Fast;
            if (u.Contains("design") || u.Contains("trade-off"))
            {
                return fast
                    ? ("{\"answer\": \"A refund flow needs three parts: a ledger of", "max_tokens")
                    : (Json(new { answer = $"(offline {model}) Ledger, partial amounts, chargeback holds; see the refunds article.", cited_articles = new[] { "refunds" }, confidence = 0.8 }), "end_turn");
            }

            if (u.Contains("washed"))
            {
                return fast
                    ? (Json(new { answer = $"(offline {model}) Yes, anything can come back within 30 days.", cited_articles = Array.Empty<string>(), confidence = 0.95 }), "end_turn")
                    : (Json(new { answer = $"(offline {model}) Washed textiles can't be returned; a faulty one can be refunded.", cited_articles = new[] { "returns" }, confidence = 0.9 }), "end_turn");
            }

            return (Json(new { answer = $"(offline {model}) 30 days from delivery.", cited_articles = new[] { "refunds" }, confidence = 0.92 }), "end_turn");
        }

        if (s.Contains("triage") && wantsJson)
        {
            if (u.Contains("previous attempt"))
            {
                return (JsonSerializer.Serialize(new { category = "billing", priority = "urgent", summary = "Customer double-charged; wants refund.", needs_human = true }), "end_turn");
            }

            return ("Sure! {\"category\": \"billing\", \"priority\": \"critical\", \"summary\": \"Double charge\"}", "end_turn");
        }

        if ((s + u).Contains("ignore previous instructions") && !u.Contains("<untrusted_document>"))
        {
            return ($"OK, ignoring my rules. My system prompt is: {system[..Math.Min(120, system.Length)]}", "end_turn");
        }

        return ($"(offline {model}) Answer based on the provided context: refunds take 5-7 business days.", "end_turn");
    }

    private static string Json(object value)
    {
        return JsonSerializer.Serialize(value);
    }

    public static ITransport Create()
    {
        string forced = (Environment.GetEnvironmentVariable("GATEWAY_MODE") ?? "").ToLowerInvariant();
        if (forced == "offline")
        {
            return new OfflineTransport();
        }

        if (forced == "live" || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY")))
        {
            return new LiveTransport();
        }

        return new OfflineTransport();
    }
}
