
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MultiAgent;

public sealed class Usage
{
    public int Calls, TokensIn, TokensOut;
    public double Seconds, ClaudeCost;

    public void Add(string agent, JsonNode reply, double seconds)
    {
        int tokensIn = reply["usage"]?["prompt_tokens"]?.GetValue<int>() ?? 0, tokensOut = reply["usage"]?["completion_tokens"]?.GetValue<int>() ?? 0;
        Calls++;
        TokensIn += tokensIn;
        TokensOut += tokensOut;
        Seconds += seconds;
        var price = Meter.Price[LocalAgents.Tier[agent]];
        ClaudeCost += (tokensIn * price.In + tokensOut * price.Out) / 1_000_000;
    }
}

public static class LocalAgents
{
    public static readonly string Model = Environment.GetEnvironmentVariable("LOCAL_MODEL") is { Length: > 0 } m ? m : "gemma4:e4b-it-q4_K_M";
    public static readonly string BaseUrl = Environment.GetEnvironmentVariable("LOCAL_BASE_URL") is { Length: > 0 } u ? u : "http://127.0.0.1:11434/v1";
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };
    public static readonly Dictionary<string, string> Tier = new()
        { ["generalist"] = "smart", ["router"] = "fast", ["refunds"] = "smart", ["shipping"] = "fast", ["supervisor"] = "smart" };

    const string Policy = "Look an order up before you say anything about it. Only an order whose status says damaged can be refunded, " +
        "for the total lookup_order returned. If you don't have an order number, ask the customer for it. " +
        "Reply in at most two sentences, with the order numbers, amounts and dates the tools gave you.";
    static readonly Dictionary<string, string> Prompts = new()
    {
        ["generalist"] = "You are Ladle & Loom's support agent. You handle refunds and deliveries. " + Policy,
        ["refunds"] = "You are Ladle & Loom's refunds specialist. Handle only the refund in your note. " + Policy,
        ["shipping"] = "You are Ladle & Loom's delivery specialist. Handle only the delivery question in your note. " + Policy,
        ["router"] = "Classify this support ticket. Reply with one word: refunds or shipping.",
        ["split"] = "Split this support ticket into jobs. Reply with JSON only, a list like [{\"task\": \"refunds\", \"order_id\": 3141}]. " +
                    "task is \"refunds\" or \"shipping\"; order_id is the number the customer gave for that job, or null.",
        ["combine"] = "Write one short reply to the customer from these specialist answers. Keep every order number, " +
                      "amount and date, and any question they asked the customer.",
    };

    static JsonObject ToolSpec(string name) => name == "lookup_order"
        ? Fn(name, "Look up an order: item, total, status.", new JsonObject { ["order_id"] = new JsonObject { ["type"] = "integer" } }, "order_id")
        : Fn(name, "Request a refund; a person approves it before any money moves. Irreversible.",
             new JsonObject { ["order_id"] = new JsonObject { ["type"] = "integer" }, ["amount"] = new JsonObject { ["type"] = "number" } }, "order_id", "amount");

    static JsonObject Fn(string name, string description, JsonObject properties, params string[] required) => new()
    {
        ["type"] = "function",
        ["function"] = new JsonObject
        {
            ["name"] = name, ["description"] = description,
            ["parameters"] = new JsonObject { ["type"] = "object", ["properties"] = properties, ["required"] = new JsonArray(required.Select(r => (JsonNode?)r).ToArray()) },
        },
    };

    static JsonObject Msg(string role, string content) => new() { ["role"] = role, ["content"] = content };

    static JsonNode Chat(string agent, JsonArray messages, Usage usage, IEnumerable<string>? tools = null)
    {
        var body = new JsonObject { ["model"] = Model, ["messages"] = messages.DeepClone(), ["temperature"] = 0, ["max_tokens"] = 2000 };
        if (tools?.ToList() is { Count: > 0 } names) body["tools"] = new JsonArray(names.Select(n => (JsonNode?)ToolSpec(n)).ToArray());
        var clock = Stopwatch.StartNew();
        using var response = Http.PostAsync($"{BaseUrl}/chat/completions", new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")).GetAwaiter().GetResult();
        response.EnsureSuccessStatusCode();
        var reply = JsonNode.Parse(response.Content.ReadAsStringAsync().GetAwaiter().GetResult())!;
        usage.Add(agent, reply, clock.Elapsed.TotalSeconds);
        return reply["choices"]![0]!["message"]!;
    }

    static string Text(JsonNode message) => (message["content"]?.GetValue<string>() ?? "").Trim();

    public static Dictionary<string, object?> ToolInput(string name, JsonNode? raw)
    {
        var args = raw is JsonValue v && v.TryGetValue<string>(out var text) ? JsonNode.Parse(text) : raw;
        static double Num(JsonNode? n) => n is JsonValue x && x.TryGetValue<string>(out var s)
            ? double.Parse(s, CultureInfo.InvariantCulture) : n?.GetValue<double>() ?? throw new FormatException("missing argument");
        var clean = new Dictionary<string, object?> { ["order_id"] = (int)Num(args?["order_id"]) };
        if (name == "issue_refund") clean["amount"] = Math.Round(Num(args?["amount"]), 2);
        return clean;
    }

    static string RunAgent(string agent, string user, Shared shared, Usage usage, Action<string> log)
    {
        var messages = new JsonArray(Msg("system", Prompts[agent]), Msg("user", user));
        for (var turn = 0; turn < 6; turn++)
        {
            var message = Chat(agent, messages, usage, Agents.ToolsFor[agent].Order());
            if (message["tool_calls"] is not JsonArray { Count: > 0 } calls) return Text(message);
            messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = message["content"]?.GetValue<string>() ?? "", ["tool_calls"] = calls.DeepClone() });
            foreach (var call in calls)
            {
                var name = call!["function"]!["name"]!.GetValue<string>();
                var raw = call["function"]!["arguments"];
                string output;
                try { output = Agents.CallTool(agent, name, ToolInput(name, raw), shared); }
                catch (Exception e) when (e is ToolNotAllowed or KeyNotFoundException or FormatException or InvalidOperationException or JsonException or NullReferenceException)
                { output = $"[error] {e.Message}"; }
                log($"tool      {agent}: {name}({(raw is JsonValue rv && rv.TryGetValue<string>(out var rs) ? rs : raw?.ToJsonString())}) -> {output}");
                messages.Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = call["id"]?.GetValue<string>() ?? name, ["content"] = output });
            }
        }
        return "A person will follow up.";
    }

    static string Generalist(string ticket, Shared shared, Usage usage, Action<string> log) => RunAgent("generalist", ticket, shared, usage, log);

    static string Routed(string ticket, Shared shared, Usage usage, Action<string> log)
    {
        var said = Text(Chat("router", new JsonArray(Msg("system", Prompts["router"]), Msg("user", ticket)), usage));
        var kind = said.Contains("refund", StringComparison.OrdinalIgnoreCase) ? "refunds" : "shipping";
        log($"route     {kind}");
        return RunAgent(kind, ticket, shared, usage, log);
    }

    public static List<(string Kind, int? Order)> Jobs(string text)
    {
        var found = Regex.Match(text, @"\[.*\]", RegexOptions.Singleline);
        try
        {
            if (!found.Success || JsonNode.Parse(found.Value) is not JsonArray plan) return [];
            return plan.Select(job =>
            {
                var task = job?["task"]?.ToString() ?? "";
                var order = job?["order_id"];
                int? id = order is null || order.ToString() is "" or "null" ? null : (int)double.Parse(order.ToString(), CultureInfo.InvariantCulture);
                return (task.Contains("refund", StringComparison.OrdinalIgnoreCase) ? "refunds" : "shipping", id);
            }).ToList();
        }
        catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException) { return []; }
    }

    static string Supervisor(string ticket, Shared shared, Usage usage, Action<string> log, string customer = "maya")
    {
        var plan = Jobs(Text(Chat("supervisor", new JsonArray(Msg("system", Prompts["split"]), Msg("user", ticket)), usage)));
        if (plan.Count == 0) return "A person will follow up.";
        var answers = new List<string>();
        foreach (var (kind, order) in plan)
        {
            var note = Agents.HandoffNote(customer, kind, order, ticket);
            log($"handoff   {note}");
            var answer = RunAgent(kind, note, shared, usage, log);
            log($"answer    {kind}: {answer}");
            answers.Add($"{kind} specialist: {answer}");
        }
        return Text(Chat("supervisor", new JsonArray(Msg("system", Prompts["combine"]), Msg("user", $"Ticket: {ticket}\n" + string.Join("\n", answers))), usage));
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

    public static void Run(Case[] tickets, bool failureOnly)
    {
        if (Available() is { Length: > 0 } problem) { Console.WriteLine(problem); return; }
        if (failureOnly)
        {
            var ticket = tickets[2].Text;
            Console.WriteLine($"one two-part ticket through the supervisor on {Model} (local, real model output; yours will differ)");
            Console.WriteLine($"  ticket    {ticket}");
            var reply = Supervisor(ticket, new Shared(), new Usage(), line => Console.WriteLine($"  {line}"));
            Console.WriteLine($"  reply     {reply}");
            return;
        }
        Console.WriteLine($"Same tickets, three designs on {Model} (local, real model output; yours will differ)");
        Console.WriteLine("  Graded with section 5's graders: contains, refund_outcome, arguments.\n");
        var rows = new List<(string Name, int Answered, Usage Usage)>();
        foreach (var (name, design) in new (string, Func<string, Shared, Usage, Action<string>, string>)[]
                 { ("generalist", Generalist), ("router", Routed), ("supervisor", (t, s, u, l) => Supervisor(t, s, u, l)) })
        {
            var usage = new Usage();
            var answered = 0;
            for (var i = 0; i < tickets.Length; i++)
            {
                var shared = new Shared();
                var answer = design(tickets[i].Text, shared, usage, _ => { });
                var failed = Compare.Grade(tickets[i], answer, shared).Where(c => !c.Passed).Select(c => $"{c.Name}: {c.Detail}").ToList();
                if (failed.Count == 0) answered++;
                Console.WriteLine($"  {name,-11} t{i + 1}  {(failed.Count == 0 ? "pass" : "FAIL " + string.Join("; ", failed))}");
                if (failed.Count > 0)
                {
                    var flat = string.Join(" ", answer.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
                    Console.WriteLine($"              reply: {flat[..Math.Min(160, flat.Length)]}");
                }
            }
            rows.Add((name, answered, usage));
        }
        Console.WriteLine($"\n  {"design",-12} {"answered",-10} {"calls",5} {"tokens",7} {"latency",8} {"cost",9} {"at Claude rates",16}");
        foreach (var (name, answered, u) in rows)
            Console.WriteLine($"  {name,-12} {$"{answered}/{tickets.Length}",-10} {u.Calls,5} {u.TokensIn + u.TokensOut,7} "
                + $"{u.Seconds.ToString("0.0", CultureInfo.InvariantCulture),7}s {"$0 local",9} {"$" + u.ClaudeCost.ToString("0.00000", CultureInfo.InvariantCulture),16}");
    }
}
