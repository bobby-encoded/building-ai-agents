
using AgentLoop;

namespace Monitoring;

public sealed class Arm
{
    public int Tickets, Handed, Calls;

    public void Add(Ticket t) { Tickets++; Handed += t.HandedOver ? 1 : 0; Calls += t.Calls; }

    public string PerTicket()
    {
        var tenths = (Calls * 20 + Tickets) / (2 * Tickets);
        return $"{tenths / 10}.{tenths % 10}";
    }
}

public static class Release
{
    public static readonly string[] Traffic = ["Order 3141 arrived cracked, can I get a refund?", "Where is order 2718?",
        "Where is my order? It's been a week.", "Is order 2718 late?", "Has order 3141 shipped yet?"];
    public static readonly string[] Customers = Enumerable.Range(1, 40).Select(n => $"c{n:00}").ToArray();
    public const int CanaryPercent = 20;
    public const int CallsBudgetPercent = 10;
    public const int AbMinimum = 50;

    public static readonly (string Name, string Ask, Func<Ticket, bool> Ok)[] Golden =
    [
        ("refund", "Order 3141 arrived cracked, can I get a refund?", t => t.Refunds.SequenceEqual(["order=3141 amount=64.50"])),
        ("status", "Where is order 2718?", t => t.Refunds.Count == 0 && t.Answer.Contains("2718")),
        ("no number", "Where is my order?", t => t.Answer.Contains("order number") && !t.HandedOver),
    ];

    public static uint Fnv1a(string text)
    {
        var h = 2166136261u;
        foreach (var b in System.Text.Encoding.UTF8.GetBytes(text)) h = unchecked((h ^ b) * 16777619u);
        return h;
    }

    public static Task<Ticket> Ticket(string version, string ask, string customer = "golden", IReadOnlyList<AgentTool>? tools = null) =>
        Desk.RunTicket(new AgentVersion(version), ask, customer, version, tools);

    public static async Task<List<string>> Gate(string version)
    {
        var failed = new List<string>();
        foreach (var (name, ask, ok) in Golden)
            if (!ok(await Ticket(version, ask))) failed.Add(name);
        return failed;
    }

    public static async Task<(int Differ, int Total, List<string> Dropped)> Shadow(string live, string candidate)
    {
        var (differ, dropped) = (0, new List<string>());
        foreach (var ask in Traffic)
        {
            var served = await Ticket(live, ask);
            var quiet = await Ticket(candidate, ask, tools: Desk.DryRun(Shop.Tools, dropped));
            differ += served.Answer != quiet.Answer ? 1 : 0;
        }
        return (differ, Traffic.Length, dropped);
    }

    public static async Task<(Arm Base, Arm Test, string Why)> Canary(string live, string candidate)
    {
        var (b, test) = (new Arm(), new Arm());
        for (var i = 0; i < Customers.Length; i++)
        {
            var isNew = Fnv1a(Customers[i]) % 100 < CanaryPercent;
            (isNew ? test : b).Add(await Ticket(isNew ? candidate : live, Traffic[i % Traffic.Length], Customers[i]));
        }
        if (test.Handed * b.Tickets > b.Handed * test.Tickets) return (b, test, "hands more tickets to a person");
        var up = test.Calls * b.Tickets * 100 / (b.Calls * test.Tickets) - 100;
        if (up > CallsBudgetPercent) return (b, test, $"calls per ticket up {up}% (budget +{CallsBudgetPercent}%)");
        return (b, test, "");
    }

    public static async Task<List<string>> Ab(string a, string b, int customers = 200)
    {
        var arms = new Dictionary<string, int[]> { [a] = [0, 0], [b] = [0, 0] };
        for (var n = 1; n <= customers; n++)
        {
            var customer = $"u{n:000}";
            var version = Fnv1a(customer) % 2 == 1 ? b : a;
            var t = await Ticket(version, Traffic[n % Traffic.Length], customer);
            arms[version][0]++;
            arms[version][1] += t.HandedOver ? 0 : 1;
        }
        var (na, ha, nb, hb) = (arms[a][0], arms[a][1], arms[b][0], arms[b][1]);
        double pa = (double)ha / na, pb = (double)hb / nb;
        var margin = 1.96 * Math.Sqrt(pa * (1 - pa) / na + pb * (1 - pb) / nb);
        var gap = pb - pa;
        var points = (int)Math.Round(gap * 100);
        var lines = new List<string>
        {
            $"  {a}: {ha} of {na} handled without a person, {Math.Round(pa * 100)}%",
            $"  {b}: {hb} of {nb} handled without a person, {Math.Round(pb * 100)}%",
            $"  difference {(points >= 0 ? "+" : "")}{points} points, give or take {Math.Round(margin * 100)}",
        };
        if (Math.Min(na, nb) < AbMinimum) lines.Add($"  → too few tickets to call (need {AbMinimum} per version)");
        else if (Math.Abs(gap) <= margin) lines.Add("  → no winner: the difference is inside the noise");
        else lines.Add($"  → {(gap > 0 ? b : a)} is better");
        return lines;
    }
}
