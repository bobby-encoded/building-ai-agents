
namespace Monitoring;

public static class Report
{
    public const double CostBudget = 0.01;
    public const double TimeBudget = 8.0;
    public const int HandoffAlert = 30;
    public const int SpotCheckAlert = 90;
    public const int SpotCheckMinimum = 20;
    public static readonly bool[] SpotChecks = [true, true, false, true, true];

    public static int Percent(int part, int whole) => whole == 0 ? 0 : (part * 200 + whole) / (2 * whole);

    public static double P95(IEnumerable<double> values)
    {
        var ordered = values.Order().ToList();
        return ordered[Math.Max(0, (95 * ordered.Count + 99) / 100 - 1)];
    }

    public static List<string> Lines(List<Ticket> tickets, bool[]? spotChecks = null)
    {
        spotChecks ??= SpotChecks;
        var n = tickets.Count;
        var perTicket = tickets.Sum(t => t.Cost) / n;
        var slow = P95(tickets.Select(t => t.Seconds));
        var handed = tickets.Count(t => t.HandedOver);
        var refunds = tickets.SelectMany(t => t.Refunds).ToList();
        var refunded = refunds.Sum(r => double.Parse(r.Split("amount=")[1]));
        var good = spotChecks.Count(x => x);

        static string Line(string name, string value, string rule, string verdict) =>
            $"  {name,-22}{value,-24}{rule,-22}{verdict}".TrimEnd();

        return
        [
            Line("tickets", n.ToString(), "", ""),
            Line("cost per ticket", $"${perTicket:F6}", $"budget ${CostBudget}", perTicket <= CostBudget ? "ok" : "OVER"),
            Line("p95 reply time", $"{slow:F1} s", $"budget {TimeBudget:F1} s", slow <= TimeBudget ? "ok" : "OVER"),
            Line("handed to a person", $"{handed} of {n}, {Percent(handed, n)}%", $"alert over {HandoffAlert}%",
                 Percent(handed, n) > HandoffAlert ? "ALERT" : "ok"),
            Line("refunds issued", $"{refunds.Count}, ${refunded:F2}", "read each one", ""),
            Line("spot-checked replies", $"{good} of {spotChecks.Length} ok, {Percent(good, spotChecks.Length)}%",
                 $"alert under {SpotCheckAlert}%",
                 spotChecks.Length < SpotCheckMinimum ? "too few to judge"
                 : Percent(good, spotChecks.Length) < SpotCheckAlert ? "ALERT" : "ok"),
        ];
    }
}
