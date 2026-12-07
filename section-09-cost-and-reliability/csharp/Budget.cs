
using System.Globalization;

namespace LlmGateway;

public sealed record ModelRow(string Name, double Quality, double CostPerTicket, double P95Seconds);

public sealed record Budget(string Name, double MaxCostPerTicket, double MaxP95Seconds, double MinQuality);

public sealed record Choice(ModelRow? Model, Dictionary<string, List<string>> Failed);

public static class Budgets
{
    public static readonly List<ModelRow> Table =
    [
        new("frontier", 0.98, 0.0310, 9.5),
        new("smart", 0.96, 0.0118, 6.2),
        new("fast", 0.88, 0.0036, 2.1),
        new("local", 0.74, 0.0000, 14.0),
    ];

    public static readonly List<Budget> Examples =
    [
        new("support replies", 0.0200, 8.0, 0.90),
        new("live chat", 0.0200, 3.0, 0.90),
        new("overnight triage", 0.0050, 60.0, 0.85),
    ];

    public static List<string> Misses(ModelRow row, Budget budget)
    {
        var output = new List<string>();
        if (row.Quality < budget.MinQuality) output.Add("quality");
        if (row.CostPerTicket > budget.MaxCostPerTicket) output.Add("cost");
        if (row.P95Seconds > budget.MaxP95Seconds) output.Add("latency");
        return output;
    }

    public static Choice ChooseModel(Budget budget, List<ModelRow> table)
    {
        var failed = table.Where(r => Misses(r, budget).Count > 0).ToDictionary(r => r.Name, r => Misses(r, budget));
        var fit = table.Where(r => !failed.ContainsKey(r.Name)).OrderBy(r => r.CostPerTicket).ThenBy(r => r.P95Seconds).FirstOrDefault();
        return new Choice(fit, failed);
    }

    static string F(double v, string format) => v.ToString(format, CultureInfo.InvariantCulture);

    public static string Describe(Budget budget, Choice choice, List<ModelRow> table)
    {
        string limits = $"≤ ${F(budget.MaxCostPerTicket, "0.0000")}, p95 ≤ {F(budget.MaxP95Seconds, "0.0")} s, quality ≥ {F(budget.MinQuality, "0.00")}";
        string Why(IEnumerable<string> names) => string.Join(", ", names.Select(n => $"{n} ({string.Join("+", choice.Failed[n])})"));
        if (choice.Model is null)
            return $"  {budget.Name,-17} {limits}\n    → none fits: {Why(choice.Failed.Keys)}.\n"
                + "    Change the design (stream, so time to first token is what users wait for) or the budget.";
        var cheaper = table.Where(r => r.CostPerTicket < choice.Model.CostPerTicket && choice.Failed.ContainsKey(r.Name)).Select(r => r.Name).ToList();
        string why = cheaper.Count > 0 ? "; cheaper ones miss: " + Why(cheaper) : "";
        return $"  {budget.Name,-17} {limits}\n    → {choice.Model.Name}{why}";
    }

    public static List<string> DemoLines()
    {
        var lines = new List<string> { "  model     quality  cost/ticket    p95" };
        lines.AddRange(Table.Select(r => $"  {r.Name,-9} {F(r.Quality, "0.00"),6}   ${F(r.CostPerTicket, "0.0000")}   {F(r.P95Seconds, "0.0"),5} s"));
        lines.Add("");
        lines.AddRange(Examples.Select(b => Describe(b, ChooseModel(b, Table), Table)));
        return lines;
    }
}
