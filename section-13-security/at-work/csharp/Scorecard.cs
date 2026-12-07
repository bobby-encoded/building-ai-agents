
namespace AgentHarness;

public record Candidate(string Name, int PerWeek, int Minutes, int WrongCost, bool Reversible, bool DataReady, bool Baseline, string Owner)
{
    public int TenthsOfHours => (PerWeek * Minutes * 10 + 30) / 60;
    public string Hours => $"{TenthsOfHours / 10}.{TenthsOfHours % 10}";
}

public static class Scorecard
{
    public static readonly Candidate[] Candidates =
    [
        new("\"Where is my order?\" replies", 400, 3, 1, true, true, true, "support lead"),
        new("Refunds for damaged items", 60, 8, 4, false, true, true, "support lead"),
        new("Linen care questions", 80, 4, 1, true, true, false, "support lead"),
        new("Matching supplier invoices", 25, 20, 3, true, false, false, ""),
        new("Product descriptions", 10, 30, 2, true, true, true, "marketing"),
        new("Approving suspicious orders", 15, 10, 5, false, true, true, "finance"),
    ];

    public static string Verdict(Candidate c)
    {
        var missing = new[] { ("no owner", c.Owner != ""), ("data not reachable", c.DataReady), ("no baseline", c.Baseline) }
            .Where(x => !x.Item2).Select(x => x.Item1).ToList();
        if (missing.Count > 0) return "not yet: " + string.Join(", ", missing);
        if (c.WrongCost >= 5) return "not first: a wrong answer costs too much";
        if (c.WrongCost >= 4 || !c.Reversible) return "later, with a person approving each action";
        return "ready";
    }

    public static List<(Candidate C, string Why)> Ranked()
    {
        var rows = Candidates.Select(c => (C: c, Why: Verdict(c))).ToList();
        var best = rows.Where(r => r.Why == "ready").OrderByDescending(r => r.C.TenthsOfHours).FirstOrDefault();
        if (best.C is not null) rows[rows.IndexOf(best)] = (best.C, "start here");
        int Group(string why) => why == "start here" ? 0 : why == "ready" ? 1 : why.StartsWith("later") ? 2 : 3;
        return rows.OrderBy(r => Group(r.Why)).ThenByDescending(r => r.C.TenthsOfHours).ToList();
    }
}
