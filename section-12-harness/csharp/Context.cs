
using System.Text.RegularExpressions;

namespace AgentHarness;

public class Notes(string path)
{
    public void Write(string fact) => File.AppendAllText(path, $"- {fact}\n");
    public string Read() => File.Exists(path) ? File.ReadAllText(path) : "";
}

public static class ContextEngineering
{
    public const string Ticket = "Any news on the replacement? Please ship it where I asked.";
    static readonly string Filler = string.Concat(Enumerable.Repeat("thanks for the update on my order, ", 9));
    public static readonly List<Msg> Conversation =
    [
        new("user", "The pour-over set from order 3141 arrived cracked. "
                    + "Please send the replacement to my studio at 12 Kiln Lane, not my home."),
        new("assistant", "Sorry about that. The replacement for order 3141 will go to 12 Kiln Lane once it's approved."),
        new("user", "Thanks. Please email me with updates. I can't take calls at work."),
        new("assistant", "Understood: updates by email only."),
        .. Enumerable.Range(0, 56).Select(i => new Msg(i % 2 == 1 ? "assistant" : "user", Filler)),
    ];
    public static readonly (string Name, string Text)[] Facts = [("the address", "Kiln Lane"), ("\"email only\"", "email")];
    public const int KeepRecent = 8;

    public static string Summarise(IEnumerable<Msg> messages)
    {
        var kept = new List<string>();
        foreach (var m in messages.Where(m => m.Role == "user"))
            foreach (var sentence in Regex.Split(m.Content.Trim(), @"(?<=[.!?])\s+"))
                if (Regex.IsMatch(sentence, @"\d|send|ship|email|call", RegexOptions.IgnoreCase) && !kept.Contains(sentence))
                    kept.Add(sentence);
        return string.Join(" ", kept);
    }

    public static (List<Msg> Messages, int Folded) Compact(List<Msg> messages, int budget)
    {
        if (Shop.Tokens(messages) <= budget) return (messages, 0);
        var start = messages.FindLastIndex(m => m.Role == "user");
        var middle = messages[1..start];
        var older = middle[..^KeepRecent];
        var recent = middle[^KeepRecent..];
        var summary = new Msg("system", $"[Summary of {older.Count} earlier messages] {Summarise(older)}");
        return ([.. messages[..1], summary, .. recent, .. messages[start..]], older.Count);
    }

    public static List<Msg> WithNotes(List<Msg> messages, Notes notes, int budget)
    {
        var pinned = new Msg("system", $"[Notes on this customer]\n{notes.Read().Trim()}");
        var (trimmed, _) = Loops.FitContext(messages, budget - pinned.Content.Length / 4);
        return [.. trimmed[..1], pinned, .. trimmed[1..]];
    }

    public static List<(string Name, List<Msg> Messages)> Strategies(Notes notes)
    {
        List<Msg> everything = [new("system", Shop.System), .. Conversation, new("user", Ticket)];
        return
        [
            ("send everything", everything),
            ("trim", Loops.FitContext(everything, Loops.ContextBudget).Messages),
            ("compact", Compact(everything, Loops.ContextBudget).Messages),
            ("notes + trim", WithNotes(everything, notes, Loops.ContextBudget)),
        ];
    }

    public static bool Has(List<Msg> messages, string text) => messages.Any(m => m.Content.Contains(text));

    public static void Demo()
    {
        Console.WriteLine("Context engineering: four ways to fill the same window (offline; the summariser is rules, not a model)\n");
        Console.WriteLine($"  A returning customer: {Conversation.Count} earlier messages, then \"{Ticket}\"");
        Console.WriteLine("  The facts the reply needs are in the first four messages: ship to 12 Kiln Lane, updates by email.\n");
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var notes = new Notes(Path.Combine(folder.FullName, "maya.md"));
            notes.Write("Replacement for order 3141 ships to her studio, 12 Kiln Lane, not home.");
            notes.Write("Updates by email only; no calls at work.");
            var rows = Strategies(notes);
            Console.WriteLine($"  {"strategy",-17} {"tokens",-7} {$"fits {Shop.ContextLimit:N0}",-11} "
                + string.Join("  ", Facts.Select(f => $"{"has " + f.Name,-18}")).TrimEnd());
            foreach (var (name, messages) in rows)
            {
                var cells = string.Join("  ", Facts.Select(f => $"{(Has(messages, f.Text) ? "yes" : "no"),-18}"));
                var fits = Shop.Tokens(messages) <= Shop.ContextLimit ? "yes" : "no";
                Console.WriteLine($"  {name,-17} {Shop.Tokens(messages).ToString("N0"),-7} {fits,-11} {cells}".TrimEnd());
            }
            var noted = rows[3].Messages;
            Console.WriteLine($"\n  Where the notes strategy's {Shop.Tokens(noted):N0} tokens go (budget {Loops.ContextBudget:N0}): system prompt "
                + $"{Shop.Tokens(noted[..1])}, notes {Shop.Tokens(noted[1..2])}, recent turns {Shop.Tokens(noted[2..^1]):N0}, "
                + $"ticket {Shop.Tokens(noted[^1..])}");
            var (_, folded) = Compact(rows[0].Messages, Loops.ContextBudget);
            Console.WriteLine($"\n== compact: one summary replaces {folded} older messages");
            Console.WriteLine($"  {rows[2].Messages[1].Content}");
            Console.WriteLine("\n== notes: notes/maya.md, written by the agent when it learned each fact, read back every turn");
            foreach (var line in notes.Read().Split('\n', StringSplitOptions.RemoveEmptyEntries)) Console.WriteLine($"  {line}");
        }
        finally { folder.Delete(recursive: true); }
        Console.WriteLine("\n  Trim is cheap and forgets. Compaction keeps what the summary kept. Notes keep what the agent wrote down.");
    }
}
