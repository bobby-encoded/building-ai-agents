
using System.Text;
using System.Text.Json.Nodes;

namespace AgentHarness;

public class RealModel : IModel
{
    public static readonly string Model = Environment.GetEnvironmentVariable("LOCAL_MODEL") is { Length: > 0 } m ? m : "gemma4:e4b-it-q4_K_M";
    public static readonly string BaseUrl = Environment.GetEnvironmentVariable("LOCAL_BASE_URL") is { Length: > 0 } u ? u : "http://127.0.0.1:11434/v1";
    public const int StopAfter = 16;
    public const int MaxTokens = 1024;
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };

    public int Calls { get; set; }
    public int TokensSent { get; private set; }
    public string Name => Model;

    static JsonObject Tool(string name, string description, string param, string about) => new()
    {
        ["type"] = "function",
        ["function"] = new JsonObject
        {
            ["name"] = name, ["description"] = description,
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject { [param] = new JsonObject { ["type"] = "string", ["description"] = about } },
                ["required"] = new JsonArray(param),
            },
        },
    };

    const string OrderId = "the 4-digit order number, digits only";
    static JsonArray Tools() =>
    [
        Tool("lookup_order", "Look up an order: item, total and status.", "order_id", OrderId),
        Tool("track_order", "Where an order is now.", "order_id", OrderId),
        Tool("refund", "Refund an order.", "order_id", OrderId),
        Tool("run_python", "Run a short Python snippet and get what it prints.", "code", "Python code that prints a result"),
    ];

    public static JsonArray ToWire(List<Msg> messages)
    {
        var wire = new JsonArray();
        var callId = "";
        for (var i = 0; i < messages.Count; i++)
        {
            var m = messages[i];
            if (m.Role == "assistant" && i + 1 < messages.Count && messages[i + 1].Role == "tool")
            {
                var parts = m.Content.Split('(', 2);
                callId = $"call_{i}";
                var args = new JsonObject { [parts[0] == "run_python" ? "code" : "order_id"] = parts[1][..^1] };
                wire.Add(new JsonObject
                {
                    ["role"] = "assistant", ["content"] = "",
                    ["tool_calls"] = new JsonArray(new JsonObject
                    {
                        ["id"] = callId, ["type"] = "function",
                        ["function"] = new JsonObject { ["name"] = parts[0], ["arguments"] = args.ToJsonString() },
                    }),
                });
            }
            else if (m.Role == "tool") wire.Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = callId, ["content"] = m.Content });
            else wire.Add(new JsonObject { ["role"] = m.Role, ["content"] = m.Content });
        }
        return wire;
    }

    public static Action FromWire(JsonNode reply)
    {
        var message = reply["choices"]![0]!["message"]!;
        var calls = message["tool_calls"] as JsonArray;
        if (calls is null || calls.Count == 0) return new(Answer: (message["content"]?.GetValue<string>() ?? "").Trim());
        var function = calls[0]!["function"]!;
        var raw = function["arguments"];
        var args = raw is JsonValue v && v.TryGetValue<string>(out var text) ? JsonNode.Parse(text) : raw;
        var value = args?["code"] ?? args?["order_id"];
        var arg = value is JsonValue s && s.TryGetValue<string>(out var str) ? str : value?.ToJsonString() ?? "";
        return new(Tool: function["name"]!.GetValue<string>(), Arg: arg);
    }

    public Action Next(List<Msg> messages)
    {
        var size = Shop.Tokens(messages);
        if (size > Shop.ContextLimit) throw new ContextOverflow($"{size} tokens is over the {Shop.ContextLimit}-token window");
        if (Calls >= StopAfter) return new(Answer: $"(the demo stopped this loop after {StopAfter} calls)");
        var body = new JsonObject
        {
            ["model"] = Model, ["messages"] = ToWire(messages), ["tools"] = Tools(), ["temperature"] = 0, ["max_tokens"] = MaxTokens,
        };
        using var response = Http.PostAsync($"{BaseUrl}/chat/completions",
            new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")).GetAwaiter().GetResult();
        response.EnsureSuccessStatusCode();
        var reply = JsonNode.Parse(response.Content.ReadAsStringAsync().GetAwaiter().GetResult())!;
        Calls++;
        TokensSent += reply["usage"]?["prompt_tokens"]?.GetValue<int>() ?? size;
        return FromWire(reply);
    }

    public static string Available()
    {
        try
        {
            using var quick = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            var models = JsonNode.Parse(quick.GetStringAsync($"{BaseUrl}/models").GetAwaiter().GetResult())!["data"]!.AsArray();
            return models.Any(m => m!["id"]!.GetValue<string>() == Model) ? "" : $"{Model} isn't pulled yet. Run: ollama pull {Model}";
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            return $"No model server at {BaseUrl}. Start Ollama (open the app, or run: ollama serve).";
        }
    }
}
