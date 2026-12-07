
using System.Text.RegularExpressions;

namespace AgentHarness;

public sealed class Crash(string message) : Exception(message);

public class Day
{
    public int Done, Compactions, SkippedRefunds;
}

public class Job(string folder)
{
    readonly string todoFile = Path.Combine(folder, "todo.md"), notesFile = Path.Combine(folder, "notes.md");

    public void Start(IEnumerable<(string Customer, string Text)> backlog)
    {
        var lines = backlog.Select((t, n) => $"- [ ] T{n + 1:00} | {t.Customer} | {t.Text}");
        File.WriteAllText(todoFile, string.Join("\n", lines) + "\n");
        File.WriteAllText(notesFile, "# notes\n");
    }

    public List<(bool Done, string Id, string Customer, string Text)> Todo() =>
        File.ReadAllLines(todoFile).Select(line =>
        {
            var p = line[6..].Split(" | ", 3);
            return (line.StartsWith("- [x]"), p[0], p[1], p[2]);
        }).ToList();

    public void Tick(string id) => File.WriteAllText(todoFile, File.ReadAllText(todoFile).Replace($"- [ ] {id} |", $"- [x] {id} |"));

    public List<string> Notes() => File.ReadAllLines(notesFile).Skip(1).ToList();

    public void Note(string line) => File.AppendAllText(notesFile, line + "\n");
}

public static class LongRun
{
    public const int ContextBudget = 100;
    static readonly (string, string)[] Templates =
    [
        ("maya", "Where is order 2718?"), ("maya", "Order 3141 arrived cracked, can I get a refund?"),
        ("leo", "Where is order 1618?"), ("maya", "Is order 2718 late? Where is it?"),
        ("leo", "Order 1618 arrived broken, refund please."), ("maya", "Following up: order 3141 arrived cracked, refund please."),
    ];
    public static readonly (string Customer, string Text)[] Backlog = Enumerable.Range(0, 24).Select(i => Templates[i % Templates.Length]).ToArray();

    public static string Short(string text, int n = 44) => text.Length <= n ? text : text[..(n - 1)] + "…";
    static int TokensOf(List<string> lines) => lines.Sum(l => l.Length / 4);

    static (string, List<int>) Default(string customer, string text)
    {
        var o = Loops.Harness(text, [], new ScriptedModel(), customer);
        return (o.Answer, o.Pending);
    }

    public static Day WorkDay(Job job, int limit, System.Action<string> log, Func<string, string, (string Answer, List<int> Queued)>? handle = null,
                              int? crashAt = null)
    {
        var day = new Day();
        var context = new List<string> { $"Job: answer the backlog in todo.md. {job.Notes().Count} lines in notes.md." };
        var since = "";
        foreach (var (done, id, customer, text) in job.Todo())
        {
            if (done) continue;
            if (day.Done == limit) break;
            var order = Regex.Match(text, @"\b(\d{4})\b");
            var earlier = order.Success ? job.Notes().FirstOrDefault(n => n.StartsWith($"refund requested: {order.Groups[1].Value} ")) ?? "" : "";
            string answer;
            if (earlier != "" && Regex.IsMatch(text, "refund", RegexOptions.IgnoreCase))
            {
                answer = $"already requested ({earlier.Split(" on ")[1]}); not asked again";
                day.SkippedRefunds++;
            }
            else
            {
                List<int> queued;
                (answer, queued) = handle is null ? Default(customer, text) : handle(customer, text);
                foreach (var n in queued) job.Note($"refund requested: {n} on {id}");
            }
            job.Tick(id);
            day.Done++;
            log($"{id} {customer,-5} {text,-56} → {Short(answer)}");
            context.Add($"{id} {customer}: {(answer.Length > 60 ? answer[..60] : answer)}");
            since = since == "" ? id : since;
            if (TokensOf(context) > ContextBudget)
            {
                job.Note($"compacted: {since}-{id} done");
                log($"  compact: context at {TokensOf(context)} tokens; {since}-{id} summarised to notes.md");
                context = [context[0], $"Summary: {since}-{id} done."];
                since = "";
                day.Compactions++;
            }
            if (crashAt is { } stop && int.Parse(id[1..]) == stop) throw new Crash($"crashed after {id} (--crash-at {stop})");
        }
        return day;
    }
}
