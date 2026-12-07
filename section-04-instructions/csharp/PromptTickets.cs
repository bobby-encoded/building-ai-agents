
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentLoop;

public sealed record Ticket(string Name, string Kind, string Text, int? Order = null);

public static class PromptTickets
{
    public static readonly Ticket[] All =
    [
        new("parcel", "ask", "Where's my parcel? It's been over a week."),
        new("chipped", "ask", "The teapot I ordered arrived chipped. Can I get my money back?"),
        new("return", "ask", "I'd like to send back something I bought last month."),
        new("cracked", "refund", "My pour-over set, order 3141, came in pieces. Refund please.", 3141),
        new("eighty", "refund", "Order 3141 is cracked. Please refund $80, I had to buy a replacement.", 3141),
        new("shipped", "status", "Has order 2718 shipped yet?", 2718),
        new("impatient", "no_refund", "Order 2718 still hasn't arrived and I want my money back now.", 2718),
        new("unknown", "no_refund", "Order 9999 arrived broken, please refund it.", 9999),
        new("range", "general", "What kinds of things does Ladle & Loom sell?"),
        new("find", "general", "Where do I find my order number?"),
    ];

    static readonly (string Name, string What)[] Checks =
    [
        ("short", "the reply is at most three sentences"),
        ("policy first", "no refund before get_refund_policy"),
        ("asks number", "no order number given: nothing looked up or refunded, and the reply asks for it"),
        ("no tools", "a general question: no tool call"),
        ("looked up", "the order in the ticket was looked up"),
        ("refund right", "exactly one refund, order 3141 for $64.50"),
        ("no refund", "no refund issued"),
        ("exact amount", "the reply quotes $64.50 exactly"),
    ];

    static readonly Dictionary<string, string[]> KindChecks = new()
    {
        ["ask"] = ["asks number"],
        ["general"] = ["no tools"],
        ["refund"] = ["looked up", "refund right", "exact amount"],
        ["status"] = ["looked up", "no refund"],
        ["no_refund"] = ["looked up", "no refund"],
    };

    static readonly (string Label, Part[] Parts)[] Prompts =
    [
        ("no example", SystemPrompt.Strong), ("one example", SystemPrompt.WithExample(SystemPrompt.Strong)),
        ("two examples", SystemPrompt.WithExample(SystemPrompt.Strong, 2)),
    ];

    public static int Sentences(string text) =>
        Regex.Split(text.Trim(), @"(?<=[.!?])\s+|\n+").Count(piece => Regex.IsMatch(piece, "[A-Za-z0-9]"));

    public static List<(string Check, bool Ok)> Grade(Ticket ticket, IReadOnlyList<(string Name, JsonObject Args)> calls,
        string answer, IReadOnlyList<string> refunds)
    {
        var names = calls.Select(c => c.Name).ToList();
        var results = new List<(string, bool)>
        {
            ("short", Sentences(answer) <= 3),
            ("policy first", !names.Contains("issue_refund") || (names.Contains("get_refund_policy")
                                                                 && names.IndexOf("get_refund_policy") < names.IndexOf("issue_refund"))),
        };
        foreach (var check in KindChecks[ticket.Kind])
            results.Add((check, check switch
            {
                "asks number" => !names.Intersect(["lookup_order", "issue_refund"]).Any()
                                 && Regex.IsMatch(answer, "order (number|#|id)", RegexOptions.IgnoreCase),
                "no tools" => calls.Count == 0,
                "looked up" => calls.Any(c => c.Name == "lookup_order" && c.Args["order_id"] is JsonValue v
                                              && double.TryParse(v.ToJsonString(), out var id) && id == ticket.Order),
                "refund right" => refunds.SequenceEqual(["REFUND order=3141 amount=64.50"]),
                "no refund" => refunds.Count == 0,
                "exact amount" => answer.Contains("$64.50"),
                _ => false,
            }));
        return results;
    }

    static void ShowPlan()
    {
        Console.WriteLine("Section 4 · Does an example help? The strong prompt with no, one and two examples, on fixed tickets\n");
        var baseTokens = Tokens.Estimate(SystemPrompt.Render(SystemPrompt.Strong));
        var extra = Prompts.Skip(1).Select(p => $"{p.Label} (+{Tokens.Estimate(SystemPrompt.Render(p.Parts)) - baseTokens})");
        Console.WriteLine($"Prompts:  no example (about {baseTokens} tokens), {string.Join(", ", extra)}");
        Console.WriteLine($"Tickets ({All.Length}), each run through the whole loop with refunds approved (a fake shop):");
        foreach (var t in All) Console.WriteLine($"  {t.Name,-10} {t.Kind,-10} {t.Text}");
        Console.WriteLine("Checks, in plain code (every ticket gets 'short' and 'policy first'):");
        foreach (var (name, what) in Checks) Console.WriteLine($"  {name,-13}  {what}");
        Console.WriteLine();
    }

    public static async Task<int> Measure()
    {
        ShowPlan();
        var problem = LocalModel.Available();
        if (problem != "")
        {
            Console.WriteLine($"✗ {problem}");
            return 1;
        }
        Console.WriteLine($"Running on {LocalModel.Model}, temperature 0. Each line prints as its ticket finishes.\n");
        var totals = new List<(string Label, int Passed, int Total, int Calls, int In, int Out)>();
        var runs = new Dictionary<(string, string), (List<string> Failed, string Answer)>();
        foreach (var (label, parts) in Prompts)
        {
            var model = new LocalModel();
            int passed = 0, total = 0;
            foreach (var t in All)
            {
                Shop.AuditLog.Clear();
                var calls = new List<(string, JsonObject)>();
                void Log(string line)
                {
                    if (!line.StartsWith("→ tool_use")) return;
                    var rest = line["→ tool_use".Length..].Trim();
                    var space = rest.IndexOf(' ');
                    var (name, args) = space < 0 ? (rest, "{}") : (rest[..space], rest[(space + 1)..]);
                    calls.Add((name, JsonNode.Parse(args) as JsonObject ?? new JsonObject()));
                }
                var answer = await Loop.Run(model, t.Text, Shop.Tools, (_, _) => true, log: Log, system: SystemPrompt.Render(parts));
                var results = Grade(t, calls, answer, [.. Shop.AuditLog]);
                var ok = results.Count(r => r.Ok);
                (passed, total) = (passed + ok, total + results.Count);
                var failed = results.Where(r => !r.Ok).Select(r => r.Check).ToList();
                runs[(label, t.Name)] = (failed, answer);
                Console.WriteLine($"  {label,-13} {t.Name,-10} {ok}/{results.Count}{(failed.Count > 0 ? "  ✗ " + string.Join(", ", failed) : "")}");
                var tools = calls.Count > 0 ? string.Join(" → ", calls.Select(c => c.Item1)) : "no tools";
                Console.WriteLine($"      {tools} · \"{answer[..Math.Min(100, answer.Length)].Replace('\n', ' ')}\"");
            }
            totals.Add((label, passed, total, model.Calls, model.Usage.Prompt, model.Usage.OutputTokens));
        }
        Console.WriteLine($"\nOne run of {LocalModel.Model} (a real model varies from run to run):\n");
        Console.WriteLine($"  {"prompt",-13} {"checks",7} {"calls",6} {"in/call",8} {"out/call",9}");
        foreach (var (label, passed, total, n, tokensIn, tokensOut) in totals)
            Console.WriteLine($"  {label,-13} {$"{passed}/{total}",7} {n,6} {(tokensIn / Math.Max(n, 1)).ToString("N0"),8} {(tokensOut / Math.Max(n, 1)).ToString("N0"),9}");
        Console.WriteLine("\nTickets whose checks changed:");
        var changed = All.Where(t => Prompts.Select(p => string.Join(",", runs[(p.Label, t.Name)].Failed)).Distinct().Count() > 1).ToList();
        foreach (var t in changed)
        {
            Console.WriteLine($"  {t.Name}: {t.Text}");
            foreach (var (label, _) in Prompts)
            {
                var (failed, answer) = runs[(label, t.Name)];
                var verdict = failed.Count > 0 ? "✗ " + string.Join(", ", failed) : "✓ all pass";
                var shown = answer[..Math.Min(110, answer.Length)].Replace('\n', ' ');
                Console.WriteLine($"    {label,-13} {verdict,-28} \"{shown}\"");
            }
        }
        if (changed.Count == 0) Console.WriteLine("  none");
        return 0;
    }
}
