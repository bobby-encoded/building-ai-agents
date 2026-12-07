
namespace AgentHarness;

public record Step(string What, string Tool);

public class ToolDown(string message) : Exception(message);

public class PlanRun
{
    public List<string> Lines = [];
    public Dictionary<string, string> Results = [];
    public int Replans;
    public bool Finished;
}

public static class Planner
{
    static readonly (int Order, string Item, decimal Total)[] Week =
        [(3141, "Ceramic pour-over set", Shop.Orders[3141].Total), (4001, "Stoneware mug", 18.00m), (4002, "Oak serving board", 42.00m)];
    static readonly Dictionary<string, Step> Alternatives = new() { ["payments_api"] = new("total the refunds", "refund_ledger_export") };

    public static List<Step> FirstPlan() =>
        [new("find damaged orders", "orders_search"), new("total the refunds", "payments_api"),
         new("draft the supplier email", "draft_email"), new("save the report", "save_report")];

    static string Show(List<Step> plan) => string.Join(" · ", plan.Select((s, i) => $"{i + 1} {s.What} ({s.Tool})"));

    static string Execute(Step step, Dictionary<string, string> results, HashSet<string> down)
    {
        if (down.Contains(step.Tool)) throw new ToolDown($"{step.Tool}: not responding");
        switch (step.Tool)
        {
            case "orders_search":
                return $"{Week.Length} damaged orders: " + string.Join(", ", Week.Select(w => w.Order));
            case "payments_api" or "refund_ledger_export":
                var source = step.Tool == "payments_api" ? "payments API" : "the ledger export";
                return $"refunds total ${Week.Sum(w => w.Total):0.00} (from {source})";
            case "draft_email":
                return $"draft: {Week.Length} items arrived damaged this week, " + results["total the refunds"].Split(" (")[0];
            default:
                return "saved as week-48-damaged-goods.md";
        }
    }

    public static PlanRun Run(bool replanning, HashSet<string> down)
    {
        var o = new PlanRun();
        var plan = FirstPlan();
        o.Lines.Add($"plan v1   {Show(plan)}");
        var i = 0;
        while (i < plan.Count)
        {
            var step = plan[i];
            try
            {
                o.Results[step.What] = Execute(step, o.Results, down);
                o.Lines.Add($"step {i + 1}    ✓ {o.Results[step.What]}");
                i++;
            }
            catch (ToolDown error)
            {
                o.Lines.Add($"step {i + 1}    ✗ {error.Message}");
                if (!replanning)
                {
                    o.Lines.Add($"result    the job failed at step {i + 1}; the steps after it never ran");
                    return o;
                }
                if (!Alternatives.TryGetValue(step.Tool, out var alternative) || o.Replans >= 2)
                {
                    o.Lines.Add($"replan    no alternative for {step.Tool}: stop");
                    o.Lines.Add($"result    handed to a person, with steps {string.Join(", ", Enumerable.Range(1, i))} done and their results attached");
                    return o;
                }
                plan[i] = alternative;
                o.Replans++;
                var kept = i == 1 ? "step 1" : $"steps 1-{i}";
                o.Lines.Add($"replan    keep {kept}; step {i + 1} now uses {plan[i].Tool}");
                o.Lines.Add($"plan v{o.Replans + 1}   {Show(plan)}");
            }
        }
        o.Finished = true;
        o.Lines.Add($"result    done, after {o.Replans} replan{(o.Replans == 1 ? "" : "s")}");
        return o;
    }
}
