
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace AgentHarness;

public static class Rot
{
    public const int NumCtx = 32_768;
    static readonly int[] HistorySizes = [0, 2_000, 8_000, 16_000];
    static readonly int[] ToolCounts = [5, 15, 30];
    const string System = "You are the Ladle & Loom support agent. Use a tool when you need facts about an order.";
    static readonly (string Ticket, string[] Right, string Order)[] Tickets =
    [
        ("Order 3141 arrived cracked, can I get a refund?", ["lookup_order", "refund"], "3141"),
        ("Where is order 2718?", ["track_order", "lookup_order"], "2718"),
        ("How much did I pay for order 1414?", ["lookup_order"], "1414"),
        ("Has order 1618 been delivered yet?", ["track_order", "lookup_order"], "1618"),
        ("Please refund order 2718, I changed my mind.", ["lookup_order", "refund"], "2718"),
    ];
    static readonly (string Role, string Text)[] Chat =
    [
        ("user", "Do you gift wrap? It's a birthday present for my sister."),
        ("assistant", "Yes, we gift wrap for free. Tick the box at checkout and add a note if you like."),
        ("user", "How should I wash the linen napkins I bought last spring?"),
        ("assistant", "Cool wash at 40 degrees, then line dry. Iron while slightly damp for the crispest finish."),
        ("user", "Is the studio shop open on Sundays?"),
        ("assistant", "The studio is open 10 to 4 on Sundays, and until 6 the rest of the week."),
        ("user", "Can I put the stoneware mugs in the microwave?"),
        ("assistant", "Yes, all our stoneware is microwave and dishwasher safe."),
    ];
    static readonly string[] Base = [.. Failures.Toolbox.Select(t => t.Name)
        .Where(n => n is "lookup_order" or "track_order" or "refund" or "run_python" or "write_note")];
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };

    static List<Msg> Filler(int size)
    {
        var chat = new List<Msg>();
        while (Shop.Tokens(chat) < size) chat.Add(new(Chat[chat.Count % Chat.Length].Role, Chat[chat.Count % Chat.Length].Text));
        return chat;
    }

    static JsonArray Toolbox(int count)
    {
        var extra = Failures.Toolbox.Select(t => t.Name).Where(n => !Base.Contains(n)).Take(count - Base.Length).ToList();
        var chosen = Failures.Toolbox.Where(t => extra.Contains(t.Name)).Concat(Failures.Toolbox.Where(t => Base.Contains(t.Name)));
        return new JsonArray([.. chosen.Select(t =>
        {
            var param = t.Name == "run_python" ? "code" : "order_id";
            return (JsonNode)new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = t.Name, ["description"] = t.About,
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "object", ["properties"] = new JsonObject { [param] = new JsonObject { ["type"] = "string" } },
                        ["required"] = new JsonArray(param),
                    },
                },
            };
        })]);
    }

    static (string Name, string Order, int Counted) Ask(string baseUrl, List<Msg> messages, JsonArray tools)
    {
        var body = new JsonObject
        {
            ["model"] = RealModel.Model, ["stream"] = false, ["tools"] = tools,
            ["messages"] = new JsonArray([.. messages.Select(m => (JsonNode)new JsonObject { ["role"] = m.Role, ["content"] = m.Content })]),
            ["options"] = new JsonObject { ["temperature"] = 0, ["num_ctx"] = NumCtx, ["num_predict"] = 512 },
        };
        var response = Http.PostAsync($"{baseUrl}/api/chat", new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")).Result;
        var reply = JsonNode.Parse(response.EnsureSuccessStatusCode().Content.ReadAsStringAsync().Result)!;
        var counted = reply["prompt_eval_count"]?.GetValue<int>() ?? 0;
        if (reply["message"]?["tool_calls"] is not JsonArray { Count: > 0 } calls) return ("", "", counted);
        var function = calls[0]!["function"]!;
        var args = function["arguments"] is JsonValue v && v.TryGetValue<string>(out var text) ? JsonNode.Parse(text) : function["arguments"];
        var order = new string((args?["order_id"]?.ToString() ?? "").Where(char.IsDigit).ToArray());
        return (function["name"]!.GetValue<string>(), order, counted);
    }

    static void Row(string label, string baseUrl, List<Msg> history, JsonArray tools)
    {
        var (passed, seen, clock) = (0, new List<int>(), Stopwatch.StartNew());
        foreach (var (ticket, right, order) in Tickets)
        {
            var (name, got, counted) = Ask(baseUrl, [new("system", System), .. history, new("user", ticket)], (JsonArray)tools.DeepClone());
            var ok = right.Contains(name) && got == order;
            passed += ok ? 1 : 0;
            seen.Add(counted);
            Console.WriteLine($"    {(ok ? "✓" : "✗")} {ticket,-48} {(name != "" ? $"{name}({got})" : "no tool call")}");
        }
        Console.WriteLine($"  {label,-28} {passed}/{Tickets.Length}   about {seen.Sum() / seen.Count:N0} prompt tokens a call, {clock.Elapsed.TotalSeconds:0} s");
    }

    public static int Run(bool local)
    {
        if (!local)
        {
            Console.WriteLine("Context rot on a real model: 35 calls to a local model through Ollama, a few minutes.");
            Console.WriteLine("  Run it with: dotnet run -- rot --local   (the README has one recorded run)");
            return 0;
        }
        var problem = RealModel.Available();
        if (problem != "") { Console.WriteLine(problem); return 1; }
        var baseUrl = RealModel.BaseUrl.EndsWith("/v1") ? RealModel.BaseUrl[..^3] : RealModel.BaseUrl;
        Console.WriteLine($"Context rot on a real model: {RealModel.Model}, running locally (one run; results vary from run to run)");
        Console.WriteLine($"  Ollama's window (num_ctx) raised to {NumCtx:N0} tokens for this test; the harness's adapter keeps it at 4,000.");
        Console.WriteLine("  Graded on the first move: the right tool with the right order number.\n");
        Console.WriteLine("  History grows (5 tools offered)");
        foreach (var size in HistorySizes) Row($"{size:N0} tokens of earlier chat", baseUrl, Filler(size), Toolbox(5));
        Console.WriteLine("\n  Tools grow (no earlier chat)");
        foreach (var count in ToolCounts) Row($"{count} tools", baseUrl, [], Toolbox(count));
        return 0;
    }
}
