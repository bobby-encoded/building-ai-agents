
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentHarness;

public class AuditLog
{
    public List<(string Line, string Hash)> Entries = [];

    static string Sha(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    public void Add(string agent, string user, string @event)
    {
        var line = $"{Entries.Count + 1}|{agent}|{user}|{@event}";
        var previous = Entries.Count > 0 ? Entries[^1].Hash : "start";
        Entries.Add((line, Sha($"{previous}|{line}")));
    }

    public int Verify()
    {
        var previous = "start";
        for (var n = 0; n < Entries.Count; n++)
        {
            if (Sha($"{previous}|{Entries[n].Line}") != Entries[n].Hash) return n + 1;
            previous = Entries[n].Hash;
        }
        return 0;
    }

    static readonly (string Old, string New, string Why)[] Edits =
    [
        ("ask:", "allow:", "'ask' → 'allow', as if no approval had been needed"),
        ("allow:", "ask:", "'allow' → 'ask', as if a person had approved it"),
        ("deny:", "allow:", "'deny' → 'allow', as if the agent had been allowed to act"),
    ];

    public (int Entry, string Change) TamperWithRefundDecision()
    {
        var refund = Entries.FindIndex(e => e.Line.Contains("refund("));
        var (line, hash) = Entries[refund + 1];
        foreach (var (old, @new, why) in Edits)
        {
            var at = line.IndexOf($" {old}", StringComparison.Ordinal);
            if (at < 0) continue;
            Entries[refund + 1] = (line[..at] + $" {@new}" + line[(at + old.Length + 1)..], hash);
            return (refund + 2, why);
        }
        throw new InvalidOperationException($"no decision to edit in: {line}");
    }
}

public static class Governance
{
    public static string InventoryPath = Path.Combine("..", "inventory.json");

    public static JsonElement Agent() => JsonDocument.Parse(File.ReadAllText(InventoryPath)).RootElement.GetProperty("agents")[0];

    public static Func<string, string, (string, string)?> AutonomyGuard(string level, double limit) => (tool, arg) =>
    {
        if (tool != "refund") return null;
        if (level == "suggest") return ("deny", "autonomy is suggest: drafted for a person to send");
        if (level == "act" && (double)Shop.Orders[int.Parse(arg)].Total <= limit)
            return ("allow", $"autonomy is act: under the ${limit:0.00} limit");
        return null;
    };
}
