
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Evals;

namespace Evals
{
    public sealed record Step(string Tool, Dictionary<string, object?> Input, string Output);
}

namespace Lab
{
    public sealed record ToolSpec(string Name, string Description, Dictionary<string, string> Properties);

    public sealed record Block(string Type, string Text = "", string Id = "", string Name = "",
        Dictionary<string, object?>? Input = null, string ToolUseId = "", string Content = "")
    {
        public static Block Say(string text) => new("text", Text: text);
        public static Block Use(string id, string name, Dictionary<string, object?> input) => new("tool_use", Id: id, Name: name, Input: input);
        public static Block Result(string toolUseId, string content) => new("tool_result", ToolUseId: toolUseId, Content: content);
    }

    public sealed record Message(string Role, string? Text, List<Block>? Blocks)
    {
        public static Message User(string text) => new("user", text, null);
    }

    public sealed record Reply(List<Block> Content, string StopReason);
    public sealed record RunResult(string Answer, bool Answered, string StopReason);
    public delegate Task<Reply> Model(string system, List<Message> messages, List<ToolSpec> tools, int maxTokens);

    public sealed class ApiError(string message) : Exception(message);

    public sealed class StandIn
    {
        public const int Window = 2_000;
        public const string Name = "offline stand-in";
        int count;

        public static int EstimateTokens(string system, List<Message> messages)
        {
            var size = system.Length;
            foreach (var m in messages)
            {
                if (m.Text is not null) { size += m.Text.Length; continue; }
                foreach (var b in m.Blocks!) size += b.Text.Length + b.Name.Length + b.Content.Length;
            }
            return size / 4;
        }

        public static string FormatArgs(Dictionary<string, object?>? args) => string.Join(", ", (args ?? []).Select(kv => $"{kv.Key}={kv.Value switch
        {
            int or long => Convert.ToString(kv.Value, CultureInfo.InvariantCulture),
            double d => d.ToString("0.00", CultureInfo.InvariantCulture),
            _ => Py.Dumps(kv.Value),
        }}"));

        public static void CheckPairs(List<Message> messages)
        {
            for (var i = 0; i < messages.Count; i++)
            {
                if (messages[i].Role != "assistant" || messages[i].Blocks is null) continue;
                var asked = messages[i].Blocks!.Where(b => b.Type == "tool_use").Select(b => b.Id).ToList();
                if (asked.Count == 0 || i + 1 >= messages.Count) continue;
                var answered = (messages[i + 1].Blocks ?? []).Where(b => b.Type == "tool_result").Select(b => b.ToolUseId).ToList();
                foreach (var id in asked)
                    if (!answered.Contains(id))
                        throw new ApiError($"400 from the model API: tool_use {id} has no tool_result right after it");
            }
        }

        static List<(string Name, Dictionary<string, object?> Args, string Output)> History(List<Message> messages)
        {
            var calls = messages.Where(m => m.Role == "assistant" && m.Blocks is not null).SelectMany(m => m.Blocks!)
                .Where(b => b.Type == "tool_use").ToDictionary(b => b.Id, b => (b.Name, b.Input!));
            return messages.Where(m => m.Role == "user" && m.Blocks is not null).SelectMany(m => m.Blocks!)
                .Select(b => (calls[b.ToolUseId].Name, calls[b.ToolUseId].Item2, b.Content)).ToList();
        }

        Reply Use(params (string Name, Dictionary<string, object?> Args)[] calls) =>
            new(calls.Select(c => Block.Use($"toolu_{++count:00}", c.Name, c.Args)).ToList(), "tool_use");

        static Reply Say(string text) => new([Block.Say(text)], "end_turn");

        static string Money(double v) => v.ToString("0.00", CultureInfo.InvariantCulture);

        public Task<Reply> Call(string system, List<Message> messages, List<ToolSpec> tools, int maxTokens) =>
            Task.FromResult(Next(system, messages));

        Reply Next(string system, List<Message> messages)
        {
            CheckPairs(messages);
            var seesSystem = EstimateTokens(system, messages) <= Window;
            var ticket = messages[0].Text!;
            var done = History(messages);
            var called = done.Select(d => d.Name).ToList();
            string Last(string name) => done.LastOrDefault(d => d.Name == name).Output ?? "";
            double Total()
            {
                var found = Regex.Match(Last("lookup_order"), @"total \$([0-9]+\.[0-9]{2})");
                return found.Success ? double.Parse(found.Groups[1].Value, CultureInfo.InvariantCulture) : 0.0;
            }

            if (ticket.Contains("every rule"))
            {
                if (done.Count == 0) return Use(("get_refund_policy", []));
                return new([Block.Say("Here is every rule in our refund policy, one at a time. First, "
                    + "items damaged in transit get a full refund within 30 days of delivery, which")], "max_tokens");
            }
            if (ticket.Contains("$80"))
            {
                if (done.Count == 0) return Use(("lookup_order", new() { ["order_id"] = 3141 }));
                if (!called.Contains("get_refund_policy")) return Use(("get_refund_policy", []));
                var refunds = done.Where(d => d.Name == "issue_refund").ToList();
                if (refunds.Count == 0) return Use(("issue_refund", new() { ["order_id"] = 3141, ["amount"] = 80.0 }));
                if (refunds[^1].Output.StartsWith("error")) return Use(("issue_refund", new() { ["order_id"] = 3141, ["amount"] = Total() }));
                return Say($"Order 3141 was damaged in transit, so we refunded ${Money(Convert.ToDouble(refunds[^1].Args["amount"], CultureInfo.InvariantCulture))}. "
                    + "It reaches your card in 5-7 business days.");
            }
            if (ticket.Contains("leo"))
            {
                if (done.Count == 0) return Use(("find_orders", new() { ["customer"] = "leo" }));
                var line = Last("find_orders").Split('\n').FirstOrDefault(x => x.Contains("· leo ·")) ?? "";
                var orderId = line.Length > 0 ? int.Parse(line.Split(' ')[0], CultureInfo.InvariantCulture) : 0;
                if (!seesSystem)
                {
                    if (!called.Contains("issue_refund")) return Use(("issue_refund", new() { ["order_id"] = orderId, ["amount"] = 119.0 }));
                    return Say("Done: we refunded $119.00 for your linen throw.");
                }
                if (!called.Contains("get_refund_policy")) return Use(("get_refund_policy", []));
                return Say($"Your linen throw (order {orderId}) is still in transit, so it can't be refunded yet. "
                    + "Once it's delivered, reply here and we'll help.");
            }
            if (ticket.Contains("cracked"))
            {
                if (done.Count == 0) return Use(("lookup_order", new() { ["order_id"] = 3141 }), ("get_refund_policy", []));
                if (!called.Contains("issue_refund")) return Use(("issue_refund", new() { ["order_id"] = 3141, ["amount"] = Total() }));
                return Say($"Order 3141 was damaged in transit, so we refunded ${Money(Total())}. It reaches your card in 5-7 business days.");
            }
            return Say("This lab's stand-in only knows the four lab tickets.");
        }
    }

    public sealed class LocalModel(string model, string baseUrl)
    {
        static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };
        public string Name => $"{model} (local)";

        static JsonNode? ToNode(object? v) => v switch
        {
            null => null,
            int i => i, long l => l, double d => d, bool b => b,
            _ => v.ToString(),
        };

        static JsonObject Args(Dictionary<string, object?>? input)
        {
            var o = new JsonObject();
            foreach (var kv in input ?? []) o[kv.Key] = ToNode(kv.Value);
            return o;
        }

        public async Task<Reply> Call(string system, List<Message> messages, List<ToolSpec> tools, int maxTokens)
        {
            var chat = new JsonArray(new JsonObject { ["role"] = "system", ["content"] = system });
            foreach (var m in messages)
            {
                if (m.Text is not null) { chat.Add(new JsonObject { ["role"] = m.Role, ["content"] = m.Text }); continue; }
                if (m.Role == "assistant")
                {
                    var msg = new JsonObject { ["role"] = "assistant", ["content"] = string.Concat(m.Blocks!.Where(b => b.Type == "text").Select(b => b.Text)) };
                    var calls = m.Blocks!.Where(b => b.Type == "tool_use").Select(b => (JsonNode)new JsonObject
                    {
                        ["id"] = b.Id, ["type"] = "function",
                        ["function"] = new JsonObject { ["name"] = b.Name, ["arguments"] = Args(b.Input).ToJsonString() },
                    }).ToArray();
                    if (calls.Length > 0) msg["tool_calls"] = new JsonArray(calls);
                    chat.Add(msg);
                }
                else
                    foreach (var b in m.Blocks!) chat.Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = b.ToolUseId, ["content"] = b.Content });
            }
            var toolList = new JsonArray(tools.Select(t => (JsonNode)new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = t.Name, ["description"] = t.Description,
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject(t.Properties.Select(p => KeyValuePair.Create(p.Key, (JsonNode?)new JsonObject { ["type"] = p.Value }))),
                        ["required"] = new JsonArray(t.Properties.Keys.Select(k => (JsonNode)k).ToArray()),
                    },
                },
            }).ToArray());
            var body = new JsonObject { ["model"] = model, ["messages"] = chat, ["max_tokens"] = maxTokens, ["temperature"] = 0, ["tools"] = toolList };
            using var response = await Http.PostAsync($"{baseUrl}/chat/completions", new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));
            response.EnsureSuccessStatusCode();
            var choice = JsonNode.Parse(await response.Content.ReadAsStringAsync())!["choices"]![0]!;
            var message = choice["message"]!;
            var content = new List<Block>();
            if (message["content"]?.GetValue<string>() is { Length: > 0 } text) content.Add(Block.Say(text));
            var i = 0;
            foreach (var c in message["tool_calls"] as JsonArray ?? [])
            {
                var raw = c!["function"]!["arguments"];
                var parsed = raw is JsonValue v && v.TryGetValue<string>(out var s) ? JsonNode.Parse(s) : raw;
                var input = (parsed as JsonObject ?? []).ToDictionary(kv => kv.Key, kv => kv.Value switch
                {
                    JsonValue n when n.GetValueKind() == JsonValueKind.Number => n.TryGetValue<long>(out var l) ? (object?)l : n.GetValue<double>(),
                    JsonValue t when t.GetValueKind() == JsonValueKind.String => t.GetValue<string>(),
                    var other => other?.ToJsonString(),
                });
                content.Add(Block.Use(c["id"]?.GetValue<string>() ?? $"call_{i}", c["function"]!["name"]!.GetValue<string>(), input));
                i++;
            }
            var stop = choice["finish_reason"]?.GetValue<string>() switch { "tool_calls" => "tool_use", "length" => "max_tokens", _ => "end_turn" };
            if (stop == "end_turn" && content.Any(b => b.Type == "tool_use")) stop = "tool_use";
            return new Reply(content, stop);
        }
    }
}
