
using System.Globalization;
using System.Text.RegularExpressions;

namespace MultiAgent;

public sealed class Meter
{
    static readonly Dictionary<string, int> PromptTokens = new() { ["generalist"] = 2400, ["router"] = 150, ["refunds"] = 900, ["shipping"] = 700, ["supervisor"] = 500 };
    public static readonly Dictionary<string, (double In, double Out)> Price = new() { ["fast"] = (0.10, 0.50), ["smart"] = (2.00, 10.00) };
    static readonly Dictionary<string, int> Latency = new() { ["fast"] = 400, ["smart"] = 1200 };
    public int Calls, Tokens, LatencyMs;
    public double Cost;

    public void Call(string agent, string tier, string ticket, int outputTokens = 60, bool parallel = false)
    {
        var tokensIn = PromptTokens[agent] + ticket.Length / 4;
        Calls++;
        Tokens += tokensIn + outputTokens;
        Cost += (tokensIn * Price[tier].In + outputTokens * Price[tier].Out) / 1_000_000;
        if (!parallel) LatencyMs += Latency[tier];
    }
}

public sealed class Shared
{
    public Dictionary<string, string> Done { get; } = [];
    public List<string> Refunds { get; } = [];
    public List<string> Escalated { get; } = [];
    public List<Evals.Step> Trajectory { get; } = [];
}

public sealed class SpecialistDown(string message) : Exception(message);
public sealed class ToolNotAllowed(string message) : Exception(message);

public sealed class Faults
{
    public HashSet<string> Flaky { get; init; } = [];
    public HashSet<string> AfterEffect { get; init; } = [];
    public HashSet<string> Broken { get; init; } = [];
}

public static class Agents
{
    public static readonly Dictionary<int, (string Item, double Total, string Status)> Orders = new()
    {
        [3141] = ("Ceramic pour-over set", 64.50, "damaged"),
        [2718] = ("Linen throw blanket", 119.00, "in transit, expected Friday"),
    };
    public const string Ask = "What's your order number? It's in your confirmation email.";
    static string Money(double v) => v.ToString("0.00", CultureInfo.InvariantCulture);

    public static string Refund(int orderId, double amount, Shared shared)
    {
        var key = $"refund:{orderId}";
        if (shared.Done.TryGetValue(key, out var earlier)) return earlier;
        string result;
        if (!Orders.TryGetValue(orderId, out var o) || o.Status != "damaged") result = $"Order {orderId} isn't eligible for a refund.";
        else
        {
            shared.Refunds.Add($"{orderId}:{Money(amount)}");
            result = $"Refund of ${Money(amount)} for order {orderId} is waiting for a person's approval.";
        }
        shared.Done[key] = result;
        return result;
    }

    public static string Lookup(int orderId) => Orders.TryGetValue(orderId, out var o)
        ? $"Order {orderId}: {o.Item}, total ${Money(o.Total)}, status: {o.Status}." : $"Order {orderId} not found.";

    public static string Track(int orderId) => Orders.TryGetValue(orderId, out var o) ? $"Order {orderId} is {o.Status}." : $"Order {orderId} not found.";

    public static List<(string Kind, int Order)> Parts(string ticket)
    {
        var found = new List<(string, int)>();
        foreach (var clause in Regex.Split(ticket, @"\band\b|;", RegexOptions.IgnoreCase))
        {
            var order = Regex.Match(clause, @"\b(\d{4})\b");
            if (!order.Success) continue;
            var kind = Regex.IsMatch(clause, "refund|cracked|broken|damaged", RegexOptions.IgnoreCase) ? "refunds" : "shipping";
            found.Add((kind, int.Parse(order.Groups[1].Value)));
        }
        return found;
    }

    public static readonly Dictionary<string, HashSet<string>> ToolsFor = new()
    {
        ["generalist"] = ["lookup_order", "issue_refund"],
        ["refunds"] = ["lookup_order", "issue_refund"],
        ["shipping"] = ["lookup_order"],
    };

    public static string CallTool(string agent, string tool, Dictionary<string, object?> args, Shared shared)
    {
        if (!ToolsFor[agent].Contains(tool)) throw new ToolNotAllowed($"{agent} has no {tool} tool");
        var orderId = Convert.ToInt32(args["order_id"], CultureInfo.InvariantCulture);
        var output = tool == "issue_refund" ? Refund(orderId, Convert.ToDouble(args["amount"], CultureInfo.InvariantCulture), shared) : Lookup(orderId);
        shared.Trajectory.Add(new Evals.Step(tool, new(args), output));
        return output;
    }

    static string Do(string kind, int order, Shared shared, string? agent = null)
    {
        agent ??= kind;
        CallTool(agent, "lookup_order", new() { ["order_id"] = order }, shared);
        var known = Orders.TryGetValue(order, out var o);
        if (kind == "refunds" && known && o.Status == "damaged")
            return CallTool(agent, "issue_refund", new() { ["order_id"] = order, ["amount"] = o.Total }, shared);
        if (kind == "refunds" && known) return $"Order {order} isn't eligible for a refund.";
        return Track(order);
    }

    public static string Generalist(string ticket, Meter meter, Shared shared)
    {
        meter.Call("generalist", "smart", ticket);
        foreach (var _ in Parts(ticket)) meter.Call("generalist", "smart", ticket);
        var answer = string.Join(" ", Parts(ticket).Select(p => Do(p.Kind, p.Order, shared, "generalist")));
        return answer.Length > 0 ? answer : Ask;
    }

    public static string Routed(string ticket, Meter meter, Shared shared)
    {
        meter.Call("router", "fast", ticket, outputTokens: 5);
        var found = Parts(ticket);
        if (found.Count == 0) return Ask;
        var (kind, order) = found[0];
        meter.Call(kind, kind == "shipping" ? "fast" : "smart", ticket);
        return Do(kind, order, shared);
    }

    public static string HandoffNote(string customer, string kind, int? orderId, string ticket) =>
        $"customer={customer}; task={kind}; order={(orderId is { } id ? id.ToString(CultureInfo.InvariantCulture) : "not given")}; their words: \"{ticket}\"";

    public static int? OrderIn(string note)
    {
        var found = Regex.Match(note, @"\border=(\d+)");
        if (!found.Success) found = Regex.Match(note, @"\b(\d{4})\b");
        return found.Success ? int.Parse(found.Groups[1].Value, CultureInfo.InvariantCulture) : null;
    }

    public static string Specialist(string kind, string note, int attempt, Shared shared, Faults faults)
    {
        if (faults.Broken.Contains(kind) || (faults.Flaky.Contains(kind) && attempt == 1)) throw new SpecialistDown($"{kind} timed out");
        var result = OrderIn(note) is { } order ? Do(kind, order, shared) : Ask;
        if (faults.AfterEffect.Contains(kind) && attempt == 1) throw new SpecialistDown($"{kind} timed out after doing the work");
        return result;
    }

    public static string Supervisor(string ticket, Meter meter, Shared shared, string customer = "maya", Faults? faults = null, Action<string>? log = null)
    {
        faults ??= new Faults();
        log ??= _ => { };
        meter.Call("supervisor", "smart", ticket);
        var answers = new List<string>();
        var found = Parts(ticket);
        for (var i = 0; i < found.Count; i++)
        {
            var (kind, order) = found[i];
            var note = HandoffNote(customer, kind, order, ticket);
            log($"handoff   {note}");
            var ok = false;
            for (var attempt = 1; attempt <= 2 && !ok; attempt++)
            {
                meter.Call(kind, kind == "shipping" ? "fast" : "smart", note, parallel: i > 0);
                try { answers.Add(Specialist(kind, note, attempt, shared, faults)); ok = true; }
                catch (SpecialistDown e) { log($"failure   {e.Message} (attempt {attempt})"); }
            }
            if (!ok)
            {
                shared.Escalated.Add($"{kind} for order {order}");
                answers.Add($"A person will follow up about order {order}.");
            }
        }
        meter.Call("supervisor", "smart", ticket);
        return answers.Count > 0 ? string.Join(" ", answers) : Ask;
    }
}
