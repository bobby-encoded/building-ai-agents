
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MemorySection;

public sealed record PastTicket(string Id, string Customer, string Text, string Reply, bool Resolved, bool Shareable);
public sealed record GoldenCase(string Ticket, string Want);
public sealed record FailedTicket(string Id, string Customer, string Text, string WentWrong);

public sealed class Lesson(int id, string text, string source)
{
    public int Id { get; } = id;
    public string Text { get; } = text;
    public string Source { get; } = source;
    public string Status { get; set; } = "draft";
}

public sealed class LessonQueue
{
    public List<Lesson> Lessons { get; } = [];

    public string Draft(string text, string source)
    {
        if (MemoryStore.Card.IsMatch(text)) return "refused: payment details never go into a lesson";
        if (MemoryStore.Instruction.IsMatch(text)) return "refused: reads like an instruction to the agent (the same check as 11.4)";
        Lessons.Add(new Lesson(Lessons.Count + 1, text, source));
        return $"queued as L{Lessons.Count}, waiting for a person";
    }

    public void Review(int lessonId, bool approve) => Lessons[lessonId - 1].Status = approve ? "approved" : "rejected";

    public List<Lesson> Approved() => Lessons.Where(l => l.Status == "approved").ToList();

    public List<(int First, int Second, string Why)> Consolidate(double threshold = 0.6)
    {
        var pairs = new List<(int, int, string)>();
        var kept = Approved();
        for (var i = 0; i < kept.Count; i++)
            for (var j = i + 1; j < kept.Count; j++)
            {
                var (a, b) = (Learning.Words(kept[i].Text), Learning.Words(kept[j].Text));
                int shared = a.Intersect(b).Count(), either = a.Union(b).Count();
                if (either > 0 && (double)shared / either >= threshold) pairs.Add((kept[i].Id, kept[j].Id, $"{shared} of {either} words shared"));
            }
        return pairs;
    }
}

public static class Learning
{
    public const string BasePrompt = "You are Ladle & Loom's support agent. Answer from the order record. A person approves every refund.";
    static readonly HashSet<string> Stop = ["a", "an", "and", "but", "came", "i", "is", "it", "my", "of", "on", "one", "order", "says", "the", "to", "where"];
    static readonly JsonElement Data = LoadData();
    static readonly JsonSerializerOptions Snake = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public static readonly List<PastTicket> Tickets = Data.GetProperty("tickets").Deserialize<List<PastTicket>>(Snake)!;
    public static readonly List<GoldenCase> Golden = Data.GetProperty("golden").Deserialize<List<GoldenCase>>(Snake)!;
    public static readonly FailedTicket Failed = Data.GetProperty("failed").Deserialize<FailedTicket>(Snake)!;

    static JsonElement LoadData()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "data", "past_tickets.json"))) dir = dir.Parent;
        if (dir is null) throw new DirectoryNotFoundException("Can't find data/past_tickets.json above the build folder.");
        return JsonDocument.Parse(File.ReadAllText(Path.Combine(dir.FullName, "data", "past_tickets.json"))).RootElement.Clone();
    }

    public static HashSet<string> Words(string text) =>
        Regex.Matches(text.ToLowerInvariant(), "[a-z0-9]+").Select(m => m.Value).Where(w => !Stop.Contains(w)).ToHashSet();

    public static string? WhyNot(PastTicket ticket, string customer)
    {
        if (!ticket.Resolved) return "not resolved";
        if (ticket.Customer != customer && !ticket.Shareable) return $"{ticket.Customer}'s ticket, not marked shareable";
        return null;
    }

    public static List<PastTicket> SimilarTickets(IEnumerable<PastTicket> tickets, string customer, string query, int k = 2)
    {
        var asked = Words(query);
        return tickets.Where(t => WhyNot(t, customer) is null)
            .Select(t => (Ticket: t, Overlap: asked.Intersect(Words(t.Text)).Count()))
            .Where(x => x.Overlap > 0)
            .OrderByDescending(x => x.Overlap).ThenBy(x => x.Ticket.Id, StringComparer.Ordinal)
            .Take(k).Select(x => x.Ticket).ToList();
    }

    public static string DraftLesson(FailedTicket failed) =>
        failed.WentWrong.Contains("asking which one")
            ? "When a ticket has no order number, ask which order before looking anything up."
            : "Check the order record before answering.";

    public static string BuildPrompt(List<PastTicket> examples, LessonQueue? queue)
    {
        var lines = new List<string> { BasePrompt };
        if (examples.Count > 0)
        {
            lines.Add("Examples from resolved tickets:");
            lines.AddRange(examples.Select(t => $"- \"{t.Text}\" -> {t.Reply}"));
        }
        var lessons = queue?.Approved() ?? [];
        if (lessons.Count > 0)
        {
            lines.Add("Lessons a person approved:");
            lines.AddRange(lessons.Select(l => $"- {l.Text} [lesson:{l.Id}]"));
        }
        return string.Join("\n", lines);
    }

    public static string StandIn(string prompt, string ticket)
    {
        var hasNumber = Regex.IsMatch(ticket, @"\b\d{4}\b");
        if (!hasNumber && prompt.Contains("no order number, ask")) return "ask_for_number";
        var asked = Words(ticket);
        var examples = Regex.Matches(prompt, "^- \"(.+)\" -> (\\w+)$", RegexOptions.Multiline)
            .Select(m => (Text: m.Groups[1].Value, Reply: m.Groups[2].Value)).ToList();
        if (examples.Count > 0)
        {
            var best = examples.MaxBy(e => asked.Intersect(Words(e.Text)).Count());
            if (asked.Intersect(Words(best.Text)).Any()) return best.Reply;
        }
        if (Regex.IsMatch(ticket, "cracked|broken", RegexOptions.IgnoreCase)) return "refund_review";
        return "status";
    }

    public static (List<bool> Passed, int Size) Score(bool useExamples, LessonQueue? queue, string customer = "maya")
    {
        var passed = new List<bool>();
        var sizes = new List<int>();
        foreach (var c in Golden)
        {
            var examples = useExamples ? SimilarTickets(Tickets, customer, c.Ticket) : [];
            var prompt = BuildPrompt(examples, queue);
            passed.Add(StandIn(prompt, c.Ticket) == c.Want);
            sizes.Add(Tok.Count(prompt));
        }
        return (passed, sizes.Sum() / sizes.Count);
    }
}
