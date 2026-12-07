
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentLoop;

public sealed class LocalModel : IChatModel
{
    public static readonly string Model = Environment.GetEnvironmentVariable("LOCAL_MODEL") is { Length: > 0 } m ? m : "gemma4:e4b-it-q4_K_M";
    public static readonly string BaseUrl = Environment.GetEnvironmentVariable("LOCAL_BASE_URL") is { Length: > 0 } u ? u : "http://127.0.0.1:11434/v1";
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };

    static readonly Dictionary<string, string> StopReasons = new()
    {
        ["stop"] = "end_turn", ["tool_calls"] = "tool_use", ["length"] = "max_tokens", ["content_filter"] = "refusal",
    };

    public Usage Usage { get; } = new();
    public int Calls { get; private set; }

    public static JsonArray ToWireTools(IReadOnlyList<AgentTool> tools) => new(tools.Select(t => (JsonNode?)new JsonObject
    {
        ["type"] = "function",
        ["function"] = new JsonObject { ["name"] = t.Name, ["description"] = t.Description, ["parameters"] = t.Schema() },
    }).ToArray());

    public static JsonArray ToWire(string system, List<Turn> history)
    {
        var wire = new JsonArray(new JsonObject { ["role"] = "system", ["content"] = system });
        foreach (var turn in history)
        {
            if (turn.Reply is { } reply)
            {
                var message = new JsonObject { ["role"] = "assistant", ["content"] = reply.Text };
                if (reply.ToolCalls.Count > 0)
                    message["tool_calls"] = new JsonArray(reply.ToolCalls.Select(c => (JsonNode?)new JsonObject
                    {
                        ["id"] = c.Id, ["type"] = "function",
                        ["function"] = new JsonObject { ["name"] = c.Name, ["arguments"] = c.Args.ToJsonString() },
                    }).ToArray());
                wire.Add(message);
            }
            else if (turn.Results is { Count: > 0 } results)
            {
                foreach (var r in results)
                    wire.Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = r.CallId, ["content"] = (r.IsError ? "[error] " : "") + r.Output });
            }
            else wire.Add(new JsonObject { ["role"] = "user", ["content"] = turn.Text });
        }
        return wire;
    }

    public static Reply FromWire(JsonNode reply, int number = 0)
    {
        var choice = reply["choices"]![0]!;
        var message = choice["message"]!;
        var calls = new List<ToolCall>();
        var i = 0;
        foreach (var call in message["tool_calls"] as JsonArray ?? [])
        {
            var function = call!["function"]!;
            var raw = function["arguments"];
            JsonNode? args;
            try { args = raw is JsonValue v && v.TryGetValue<string>(out var text) ? JsonNode.Parse(text) : raw?.DeepClone(); }
            catch (JsonException) { args = null; }
            var parsed = args as JsonObject ?? new JsonObject { ["unparsed"] = raw?.ToJsonString() };
            calls.Add(new ToolCall(call["id"]?.GetValue<string>() is { Length: > 0 } id ? id : $"call_{number}_{i}",
                function["name"]!.GetValue<string>(), parsed));
            i++;
        }
        var finish = choice["finish_reason"]?.GetValue<string>() ?? "stop";
        var stop = calls.Count > 0 ? "tool_use" : StopReasons.GetValueOrDefault(finish, finish);
        var usage = new Usage(reply["usage"]?["prompt_tokens"]?.GetValue<int>() ?? 0, reply["usage"]?["completion_tokens"]?.GetValue<int>() ?? 0);
        return new Reply((message["content"]?.GetValue<string>() ?? "").Trim(), calls, StopReason: stop, Usage: usage);
    }

    public async Task<Reply> Create(string system, List<Turn> history, IReadOnlyList<AgentTool> tools)
    {
        var body = new JsonObject
        {
            ["model"] = Model, ["messages"] = ToWire(system, history), ["tools"] = ToWireTools(tools),
            ["max_tokens"] = Tokens.MaxTokens, ["temperature"] = 0,
        };
        using var response = await Http.PostAsync($"{BaseUrl}/chat/completions",
            new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));
        response.EnsureSuccessStatusCode();
        var reply = FromWire(JsonNode.Parse(await response.Content.ReadAsStringAsync())!, Calls);
        Usage.Add(reply.Usage);
        Calls++;
        return reply;
    }

    public static string Available()
    {
        try
        {
            using var quick = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            var models = JsonNode.Parse(quick.GetStringAsync($"{BaseUrl}/models").GetAwaiter().GetResult())!["data"]!.AsArray();
            return models.Any(x => x!["id"]!.GetValue<string>() == Model) ? "" : $"{Model} isn't pulled yet. Run: ollama pull {Model}";
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            return $"No model server at {BaseUrl}. Start Ollama (open the app, or run: ollama serve).";
        }
    }
}
