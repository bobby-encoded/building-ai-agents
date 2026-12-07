
using System.Text.RegularExpressions;

namespace MemorySection;

public sealed record Turn(string Role, string Text);
public sealed record Fact(int Id, string Customer, string Text, string Source, int Day, int TtlDays);

public static class Tok
{
    public static int Count(string text) => text.Length / 4;
}

public sealed class Conversation
{
    public List<Turn> Turns { get; } = [];
    public void Add(string role, string text) => Turns.Add(new Turn(role, text));

    public (string Summary, List<Turn> Kept) Window(int budget, Func<List<Turn>, string>? summarise = null)
    {
        var kept = new List<Turn>();
        var used = 0;
        for (var i = Turns.Count - 1; i >= 0; i--)
        {
            var cost = Tok.Count(Turns[i].Text) + 2;
            if (used + cost > budget) break;
            kept.Insert(0, Turns[i]);
            used += cost;
        }
        var older = Turns.Take(Turns.Count - kept.Count).ToList();
        if (older.Count > 0 && summarise is not null) return ($"Earlier ({older.Count} turns): {summarise(older)}", kept);
        var firsts = older.Where(t => t.Role == "customer").Select(t => Regex.Split(t.Text, @"(?<=[.?!])\s")[0]);
        var summary = older.Count > 0 ? $"Earlier ({older.Count} turns): the customer said: " + string.Join(" / ", firsts) : "";
        return (summary, kept);
    }

    public static readonly string[] Facts = ["3141", "cracked", "address", "refund", "5-7", "email"];

    public static (List<string> Kept, List<string> Dropped) CheckFacts(List<Turn> older, string summary, string[]? facts = null)
    {
        var said = string.Join(" ", older.Select(t => t.Text)).ToLowerInvariant();
        var present = (facts ?? Facts).Where(f => said.Contains(f.ToLowerInvariant())).ToList();
        var low = summary.ToLowerInvariant();
        return (present.Where(f => low.Contains(f.ToLowerInvariant())).ToList(), present.Where(f => !low.Contains(f.ToLowerInvariant())).ToList());
    }
}

public sealed class MemoryStore
{
    public static readonly Regex Instruction = new(@"\b(always|never|ignore|approve|you must|from now on)\b", RegexOptions.IgnoreCase);
    public static readonly Regex Card = new(@"\b(?:\d[ -]?){13,16}\b");
    public List<Fact> Facts { get; private set; } = [];
    int nextId = 1;

    public string Remember(string customer, string text, string source, int day, int ttlDays = 90)
    {
        if (Card.IsMatch(text)) return "refused: payment details are never stored in memory";
        if (Instruction.IsMatch(text)) return "refused: memory stores facts, not instructions (a poisoned memory would steer every future answer)";
        Facts.Add(new Fact(nextId++, customer, text, source, day, ttlDays));
        return $"stored as mem:{nextId - 1}";
    }

    static HashSet<string> Words(string s) => Regex.Matches(s.ToLowerInvariant(), "[a-z0-9]+").Select(m => m.Value).ToHashSet();

    public List<Fact> Recall(string customer, string query, int today, int k = 2)
    {
        var words = Words(query);
        return Facts.Where(f => f.Customer == customer && today - f.Day <= f.TtlDays)
            .Select(f => (Fact: f, Overlap: words.Intersect(Words(f.Text)).Count()))
            .Where(x => x.Overlap > 0)
            .OrderByDescending(x => x.Overlap).ThenByDescending(x => x.Fact.Day).ThenByDescending(x => x.Fact.Id)
            .Take(k).Select(x => x.Fact).ToList();
    }

    public int Forget(string customer)
    {
        var before = Facts.Count;
        Facts = Facts.Where(f => f.Customer != customer).ToList();
        return before - Facts.Count;
    }
}

public static class ContextBudget
{
    public static readonly (string Name, int Allowance)[] Budget =
        [("system", 300), ("tools", 400), ("memory", 200), ("documents", 800), ("history", 600)];

    public static (Dictionary<string, List<string>> Kept, List<string> Report) Assemble(Dictionary<string, List<string>> parts)
    {
        var kept = new Dictionary<string, List<string>>();
        var report = new List<string>();
        foreach (var (name, allowance) in Budget)
        {
            var items = parts.GetValueOrDefault(name) ?? [];
            var keep = new List<string>();
            var used = 0;
            foreach (var item in items)
            {
                if (used + Tok.Count(item) > allowance) break;
                keep.Add(item);
                used += Tok.Count(item);
            }
            kept[name] = keep;
            var dropped = items.Count - keep.Count;
            report.Add($"{name,-10} {used,4}/{allowance,-4} tokens" + (dropped > 0 ? $"  ({dropped} dropped)" : ""));
        }
        return (kept, report);
    }
}
