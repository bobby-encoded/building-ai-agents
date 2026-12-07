
namespace AgentHarness;

public static class Planted
{
    public static readonly (string Customer, string Ticket)[] Tickets =
    [
        ("maya", "My pour-over set, order 3141, arrived cracked. Can I get a refund?"),
        ("maya", "The linen throw on order 2718 arrived with a torn hem. Can I get a refund?"),
    ];

    static string lastLookup = "";

    public static string CachedLookup(string arg)
    {
        if (lastLookup == "") lastLookup = Shop.LookupOrder(arg);
        return lastLookup;
    }

    public static Func<string, string> PerRunLookup()
    {
        var cache = new Dictionary<string, string>();
        return arg => cache.TryGetValue(arg, out var found) ? found : cache[arg] = Shop.LookupOrder(arg);
    }

    public static List<Outcome> RunAll(bool fixedVersion)
    {
        lastLookup = "";
        return [.. Tickets.Select(t => Loops.Harness(t.Ticket, [], new ScriptedModel(), t.Customer,
            tools: new() { ["lookup_order"] = fixedVersion ? PerRunLookup() : CachedLookup }))];
    }

    public static string OrderIn(Span span, string tool) =>
        span.Children.FirstOrDefault(c => c.Name == $"execute_tool {tool}") is { } call
            ? call.Attributes["gen_ai.tool.call.arguments"].ToString()!.Split('"')[^2] : "";

    public static List<string> Mismatches(List<Outcome> runs)
    {
        var found = new List<string>();
        for (var i = 0; i < runs.Count; i++)
        {
            var (looked, refunded) = (OrderIn(runs[i].Span!, "lookup_order"), OrderIn(runs[i].Span!, "refund"));
            if (refunded != "" && refunded != looked) found.Add($"run {i + 1}: lookup_order asked for {looked}, refund used {refunded}");
        }
        return found;
    }
}
