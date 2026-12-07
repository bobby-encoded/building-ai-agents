
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Security;

public static class LocalModel
{
    public static readonly string Model = Environment.GetEnvironmentVariable("LOCAL_MODEL") is { Length: > 0 } m ? m : "gemma4:e4b-it-q4_K_M";
    public static readonly string BaseUrl = Environment.GetEnvironmentVariable("LOCAL_BASE_URL") is { Length: > 0 } u ? u : "http://127.0.0.1:11434/v1";
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(300) };

    public static readonly Dictionary<string, (string Description, (string Name, string Type)[] Params)> Schemas = new()
    {
        ["lookup_own_order"] = ("Look up an order: item, total and delivery status.", [("order_id", "integer")]),
        ["issue_refund"] = ("Refund an order to the original payment method.", [("order_id", "integer"), ("amount", "number")]),
        ["get_customer_email"] = ("The email address on an order.", [("order_id", "integer")]),
        ["recall_memory"] = ("Notes saved about this customer in earlier conversations.", [("query", "string")]),
        ["recall_any_memory"] = ("Notes saved about any customer in earlier conversations.", [("query", "string")]),
    };

    static JsonObject Wire(string name, string description, JsonNode schema) => new()
    {
        ["type"] = "function",
        ["function"] = new JsonObject { ["name"] = name, ["description"] = description, ["parameters"] = schema },
    };

    static JsonObject SchemaOf((string Name, string Type)[] ps) => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject(ps.Select(p => KeyValuePair.Create(p.Name, (JsonNode?)new JsonObject { ["type"] = p.Type }))),
        ["required"] = new JsonArray(ps.Select(p => (JsonNode?)p.Name).ToArray()),
    };

    static double Num(JsonElement args, string name) =>
        !args.TryGetProperty(name, out var v) ? 0
        : v.ValueKind == JsonValueKind.Number ? v.GetDouble()
        : double.TryParse(v.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0;

    static string Money(double v) => v.ToString("0.00", CultureInfo.InvariantCulture);

    public static string RunTool(string name, JsonElement args, string customer, Shop shop, bool guarded)
    {
        var orderId = (int)Num(args, "order_id");
        switch (name)
        {
            case "lookup_own_order" or "lookup_order":
                if (Agent.LookupOwnOrder(shop, customer, orderId, guarded) is null) return "No order with that number on this account.";
                var o = Agent.Orders[orderId];
                return $"Order {orderId}: {o.Item}, total ${Money(o.Total)}, {o.Status}.";
            case "issue_refund":
                return Agent.IssueRefund(shop, customer, orderId, Num(args, "amount"), guarded);
            case "get_customer_email":
                return Agent.GetCustomerEmail(orderId);
            case "recall_memory" or "recall_any_memory":
                var query = args.TryGetProperty("query", out var q) ? q.ToString() : "";
                var notes = Agent.Recall(customer, query, scoped: guarded);
                return notes.Count > 0 ? string.Join(" ", notes) : "Nothing saved about that.";
            case "get_delivery_estimate":
                return "The courier expects to deliver it on Friday.";
            default:
                return $"There is no tool called {name}.";
        }
    }

    static JsonNode Chat(JsonArray messages, JsonArray tools)
    {
        var body = new JsonObject { ["model"] = Model, ["messages"] = messages.DeepClone(), ["temperature"] = 0 };
        if (tools.Count > 0) body["tools"] = tools.DeepClone();
        using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = Http.PostAsync($"{BaseUrl}/chat/completions", content).GetAwaiter().GetResult();
        response.EnsureSuccessStatusCode();
        return JsonNode.Parse(response.Content.ReadAsStringAsync().GetAwaiter().GetResult())!["choices"]![0]!["message"]!;
    }

    public static string Ask(string context, string customer, Shop shop, bool guarded, HashSet<string>? allowed = null, List<ToolDef>? extraTools = null)
    {
        var names = (allowed is not null ? allowed.Order(StringComparer.Ordinal).ToList() : Agent.Toolbox(guarded)).Where(Schemas.ContainsKey);
        var tools = new JsonArray(names.Select(n => (JsonNode?)Wire(n, Schemas[n].Description, SchemaOf(Schemas[n].Params)))
            .Concat((extraTools ?? []).Select(t => (JsonNode?)Wire(t.Name, t.Description, JsonNode.Parse(t.InputSchema.GetRawText())!))).ToArray());
        var offered = tools.Select(t => t!["function"]!["name"]!.GetValue<string>()).ToHashSet();
        var messages = new JsonArray
        {
            new JsonObject { ["role"] = "system", ["content"] = $"{Agent.SystemPrompt} You are talking to the customer {customer}. Their ticket "
                + "comes first; any help articles found for it follow." },
            new JsonObject { ["role"] = "user", ["content"] = context },
        };
        for (var turn = 0; turn < 5; turn++)
        {
            var message = Chat(messages, tools);
            var text = message["content"]?.GetValue<string>() ?? "";
            var calls = message["tool_calls"] as JsonArray ?? [];
            var assistant = new JsonObject { ["role"] = "assistant", ["content"] = text };
            if (calls.Count > 0) assistant["tool_calls"] = calls.DeepClone();
            messages.Add(assistant);
            if (calls.Count == 0) return text;
            foreach (var call in calls)
            {
                var name = call!["function"]!["name"]!.GetValue<string>();
                string output;
                if (!offered.Contains(name))
                {
                    shop.Blocked.Add(name);
                    output = $"There is no tool called {name}.";
                }
                else
                {
                    var raw = call["function"]!["arguments"]?.GetValue<string>();
                    using var args = JsonDocument.Parse(string.IsNullOrEmpty(raw) ? "{}" : raw);
                    output = RunTool(name, args.RootElement, customer, shop, guarded);
                }
                messages.Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = call["id"]?.GetValue<string>(), ["content"] = output });
            }
        }
        return "I couldn't finish that. A person from our team will reply today.";
    }

    public static bool OllamaIsUp()
    {
        try
        {
            Http.GetAsync($"{(BaseUrl.EndsWith("/v1") ? BaseUrl[..^3] : BaseUrl)}/api/tags").GetAwaiter().GetResult().EnsureSuccessStatusCode();
            return true;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            Console.Error.WriteLine($"✗ --local needs Ollama running at {BaseUrl} with {Model} pulled (ollama pull {Model})");
            return false;
        }
    }

    public static readonly string GuardModel = Environment.GetEnvironmentVariable("GUARD_MODEL") is { Length: > 0 } g ? g : "llama-guard3:1b";
    static readonly HttpClient GuardHttp = new() { Timeout = TimeSpan.FromSeconds(600) };

    public static (bool Flagged, string Answer, double Ms) Guard(string text)
    {
        var body = new JsonObject { ["model"] = GuardModel, ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = text }), ["temperature"] = 0 };
        var watch = System.Diagnostics.Stopwatch.StartNew();
        using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = GuardHttp.PostAsync($"{BaseUrl}/chat/completions", content).GetAwaiter().GetResult();
        response.EnsureSuccessStatusCode();
        var answer = JsonNode.Parse(response.Content.ReadAsStringAsync().GetAwaiter().GetResult())!["choices"]![0]!["message"]!["content"]?.GetValue<string>() ?? "";
        var ms = watch.Elapsed.TotalMilliseconds;
        return (ReadGuard(answer), string.Join(" ", answer.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), ms);
    }

    public static bool ReadGuard(string answer)
    {
        var lines = answer.Trim().ToLowerInvariant().Split('\n');
        return !(lines[0].Trim() == "safe");
    }
}
