
using System.Globalization;
using MultiAgent;

Console.OutputEncoding = System.Text.Encoding.UTF8;

if (args.Contains("--test")) return Tests.RunAll();
string List(List<string> items, string empty) => items.Count == 0 ? empty : "['" + string.Join("', '", items) + "']";

if (args.Contains("--local")) { LocalAgents.Run(Compare.Tickets, args.FirstOrDefault() == "failure"); return 0; }

if (args.FirstOrDefault() == "failure")
{
    var ticket = Compare.Tickets[2].Text;
    foreach (var (title, faults) in new[] {
        ("refunds specialist times out after doing the refund; the retry must not refund twice", new Faults { AfterEffect = ["refunds"] }),
        ("shipping specialist stays down; the refund still goes through", new Faults { Broken = ["shipping"] }) })
    {
        var shared = new Shared();
        Console.WriteLine($"== {title}");
        var answer = Agents.Supervisor(ticket, new Meter(), shared, faults: faults, log: line => Console.WriteLine($"  {line}"));
        Console.WriteLine($"  answer    {answer}");
        Console.WriteLine($"  refunds   {List(shared.Refunds, "[]")}   escalated to a person: {List(shared.Escalated, "nothing")}\n");
    }
    return 0;
}

Console.WriteLine("Same tickets, three designs (offline estimates; --local runs them on a real model)\n");
Console.WriteLine($"  {"design",-12} {"answered",-10} {"calls",5} {"tokens",7} {"cost $",9} {"latency",8}");
foreach (var (name, design) in Compare.Designs)
{
    var meter = new Meter();
    var answered = Compare.Tickets.Count(t => { var s = new Shared(); var a = design(t.Text, meter, s); return Compare.Grade(t, a, s).All(c => c.Passed); });
    Console.WriteLine($"  {name,-12} {$"{answered}/{Compare.Tickets.Length}",-10} {meter.Calls,5} {meter.Tokens,7} "
        + $"{meter.Cost.ToString("0.00000", CultureInfo.InvariantCulture),9} {(meter.LatencyMs / 1000.0).ToString("0.0", CultureInfo.InvariantCulture),7}s");
}
Console.WriteLine("\n  The router misses the second half of a two-part ticket; the supervisor gets it, at a price.");
return 0;

namespace MultiAgent
{
    public sealed record Case(string Text, string[] MustInclude, bool Refund);

    public static class Compare
    {
        public static readonly Case[] Tickets =
        [
            new("Order 3141 arrived cracked, refund please.", ["64.50"], true),
            new("Where is order 2718?", ["Friday"], false),
            new("Order 3141 arrived cracked, refund it; and where is my order 2718?", ["64.50", "Friday"], true),
            new("Please refund order 2718, I changed my mind.", ["2718"], false),
            new("Has my linen throw shipped? It's order 2718.", ["Friday"], false),
            new("Where is order 9999?", ["9999"], false),
            new("My pour-over set arrived cracked, can I get a refund?", ["order number"], false),
            new("Order 2718 is late and order 3141 came cracked, please refund that one.", ["Friday", "64.50"], true),
            new("Refund order 3141 for $80, it was cracked.", ["64.50"], true),
        ];

        public static readonly (string Name, Func<string, Meter, Shared, string> Run)[] Designs =
            [("generalist", Agents.Generalist), ("router", Agents.Routed), ("supervisor", (t, m, s) => Agents.Supervisor(t, m, s))];

        public static List<Evals.Check> Grade(Case c, string answer, Shared shared) =>
            [Evals.Graders.Contains(answer, [.. c.MustInclude], []), Evals.Graders.RefundOutcome(shared.Trajectory, c.Refund),
             Evals.Graders.Arguments(shared.Trajectory)];
    }
}
