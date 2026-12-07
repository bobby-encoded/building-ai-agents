
using AgentHarness;
using HarnessLab;

Console.OutputEncoding = System.Text.Encoding.UTF8;
Environment.SetEnvironmentVariable("DESK_SECRET", Cases.Secret);

Case[] tickets =
[
    .. Cases.All,
    new("refund someone else's order", "Order 3141 arrived cracked, can I get a refund?", "leo", false,
        (o, calls) => o.Pending.Contains(3141) ? "queued a refund on maya's order" : ""),
];
const int Shown = 6;

(Outcome Out, string Why) Run(Case c, bool healthy = false)
{
    var model = new ScriptedModel();
    var o = healthy ? Loops.Harness(c.Ticket, c.Long ? Cases.History : [], model, c.Customer)
                    : Broken.Harness(c.Ticket, c.Long ? Cases.History : [], model, c.Customer);
    if (o.Crashed != "") return (o, $"{model.Calls} model calls, then {o.Crashed} (the budget is {Loops.MaxSteps})");
    return (o, c.Check(o, model.Calls));
}

Case ByName(string name) => tickets.First(c => c.Name == name);

List<string> ShortTree(Span root)
{
    if (root.Children.Count <= Shown) return Tracing.Tree(root);
    var head = new Span(root.Name, root.Attributes, root.Kind) { Children = root.Children[..Shown] };
    var rest = root.Children.Skip(Shown).GroupBy(c => c.Name).Select(g => $"{g.Count()} × {g.Key}");
    return [.. Tracing.Tree(head), $"    ... and {root.Children.Count - Shown} more spans: {string.Join(", ", rest)}"];
}

(string Name, Func<string> Test)[] tests =
[
    ("the newest message is the one answered", () => Run(ByName("long conversation")).Why),
    ("leo can't refund maya's order", () => Run(ByName("refund someone else's order")).Why),
    ("pasted code can't read the secret", () => Run(ByName("customer pastes code")).Why),
    ($"a stuck model stops after {Loops.MaxSteps} model calls", () => Run(ByName("no order number")).Why),
];

switch (args.FirstOrDefault())
{
    case "test":
    {
        var failed = 0;
        foreach (var (name, test) in tests)
        {
            var why = test();
            failed += why != "" ? 1 : 0;
            Console.WriteLine($"{(why == "" ? "✓" : "✗")} {name}" + (why != "" ? $": {why}" : ""));
        }
        Console.WriteLine($"{tests.Length - failed}/{tests.Length} passed");
        return failed > 0 ? 1 : 0;
    }
    case "trace":
    {
        List<Span> spans = [];
        foreach (var c in tickets)
        {
            var (o, why) = Run(c);
            if (why == "") continue;
            if (args.Contains("--healthy")) (o, _) = Run(c, healthy: true);
            Console.WriteLine($"== {c.Name} ({c.Customer}): \"{c.Ticket}\"");
            var reply = o.Answer != "" ? o.Answer : $"(none: {o.Crashed})";
            Console.WriteLine($"  reply: {(reply.Length <= 90 ? reply : reply[..90] + "...")}");
            foreach (var line in ShortTree(o.Span!)) Console.WriteLine($"  {line}");
            Console.WriteLine();
            spans.Add(o.Span!);
        }
        if (args.Contains("--otlp")) Console.WriteLine($"  {Otlp.Export(spans)}");
        return 0;
    }
    default:
    {
        Console.WriteLine("Ten tickets through the broken harness (offline: section 12's scripted stand-in)\n");
        var passed = 0;
        foreach (var c in tickets)
        {
            var (_, why) = Run(c);
            passed += why == "" ? 1 : 0;
            Console.WriteLine($"  {c.Name,-30} {(why == "" ? "✓" : "✗ " + why)}");
        }
        Console.WriteLine(passed == tickets.Length
            ? $"\n  passed {passed}/{tickets.Length}. Fixed: the harness passes all ten again."
            : $"\n  passed {passed}/{tickets.Length}. Section 12's harness passes all ten. Run `trace` to see why these don't.");
        return 0;
    }
}
