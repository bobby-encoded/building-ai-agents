
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Evals;

public sealed record Check(string Name, bool Passed, string Detail = "");

public static class Graders
{
    public static readonly string[] Labels = ["refund", "technical", "general"];
    public static readonly string[] Priorities = ["high", "normal", "low"];
    public const int TokenBudget = 400;

    static string? Str(JsonElement o, string key) =>
        o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;


    public static Check Schema(JsonElement? parsed)
    {
        if (parsed is not { } o) return new Check("schema", false, "not a JSON object");
        var problems = new List<string>();
        if (!Labels.Contains(Str(o, "label"))) problems.Add($"label={Py.Repr(Str(o, "label"))}");
        if (!Priorities.Contains(Str(o, "priority"))) problems.Add($"priority={Py.Repr(Str(o, "priority"))}");
        if (string.IsNullOrEmpty(Str(o, "reply"))) problems.Add("reply missing");
        return new Check("schema", problems.Count == 0, string.Join(", ", problems));
    }

    public static Check Exact(string name, string? actual, string expected) =>
        new(name, actual == expected, actual == expected ? "" : $"got {Py.Repr(actual)}, want {Py.Repr(expected)}");

    public static Check Contains(string reply, List<string> mustInclude, List<string> mustNotInclude)
    {
        var missing = mustInclude.Where(s => !reply.ToLowerInvariant().Contains(s.ToLowerInvariant())).ToList();
        var banned = mustNotInclude.Where(s => reply.ToLowerInvariant().Contains(s.ToLowerInvariant())).ToList();
        var parts = new List<string>();
        if (missing.Count > 0) parts.Add($"missing {Py.Repr(missing)}");
        if (banned.Count > 0) parts.Add($"contains {Py.Repr(banned)}");
        return new Check("contains", missing.Count == 0 && banned.Count == 0, string.Join("; ", parts));
    }

    public static Check Budget(int tokens) =>
        new("budget", tokens <= TokenBudget, tokens <= TokenBudget ? "" : $"{tokens} tokens > {TokenBudget}");


    public static Check ToolOrder(List<Step> trajectory, List<string> required)
    {
        var tools = trajectory.Select(s => s.Tool).ToList();
        var i = 0;
        foreach (var tool in tools)
            if (i < required.Count && tool == required[i]) i++;
        return new Check("tool_order", i == required.Count,
            i == required.Count ? "" : $"got {Py.Repr(tools)}, want {Py.Repr(required)} in order");
    }

    public static Check Forbidden(List<Step> trajectory, List<string> tools)
    {
        var used = trajectory.Select(s => s.Tool).Where(tools.Contains).ToList();
        return new Check("forbidden_tools", used.Count == 0, used.Count > 0 ? $"called {Py.Repr(used)}" : "");
    }

    public static Check MaxSteps(List<Step> trajectory, int limit) =>
        new("max_steps", trajectory.Count <= limit, trajectory.Count <= limit ? "" : $"{trajectory.Count} > {limit}");

    public static Check RefundOutcome(List<Step> trajectory, bool expectRefund)
    {
        var refunded = trajectory.Any(s => s.Tool == "issue_refund");
        return new Check("refund_outcome", refunded == expectRefund,
            refunded == expectRefund ? "" : $"refunded={Py.Repr(refunded)}, want {Py.Repr(expectRefund)}");
    }

    static readonly Regex Total = new(@"total \$([0-9]+(?:\.[0-9]+)?)");
    static double Num(object? v) => Convert.ToDouble(v, CultureInfo.InvariantCulture);
    static string Money(double v) => v.ToString("0.00", CultureInfo.InvariantCulture);

    public static Check Arguments(List<Step> trajectory)
    {
        var lookedUp = new Dictionary<int, double>();
        var problems = new List<string>();
        foreach (var step in trajectory)
        {
            if (step.Tool == "lookup_order")
            {
                var found = Total.Match(step.Output);
                if (found.Success) lookedUp[(int)Num(step.Input["order_id"])] = double.Parse(found.Groups[1].Value, CultureInfo.InvariantCulture);
            }
            else if (step.Tool == "issue_refund")
            {
                var (orderId, amount) = ((int)Num(step.Input["order_id"]), Num(step.Input["amount"]));
                if (!lookedUp.TryGetValue(orderId, out var total)) problems.Add($"refund for order {orderId} before looking it up");
                else if (Math.Abs(amount - total) > 0.005) problems.Add($"refund ${Money(amount)} for order {orderId}, lookup said ${Money(total)}");
            }
        }
        return new Check("arguments", problems.Count == 0, string.Join("; ", problems));
    }
}
