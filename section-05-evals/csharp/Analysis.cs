
using System.Text.Json;

namespace Evals;

public static class Analysis
{
    public static List<JsonElement> ReadJsonl(string name)
    {
        var path = Path.Combine(Harness.Data, name);
        return File.Exists(path) ? Harness.ReadJsonl(name) : [];
    }

    static string S(JsonElement e, string key) => e.GetProperty(key).GetString()!;

    public static int Percent(int part, int whole) => whole == 0 ? 0 : (part * 100 + whole / 2) / whole;


    static async Task<Dictionary<string, object?>> RunOne(JsonElement ticket, string version, string model, string date)
    {
        var text = S(ticket, "text");
        var triage = await Sut.Triage(text, version, live: true);
        string Field(string key) => triage.Parsed is { } p && p.TryGetProperty(key, out var v)
            ? (v.ValueKind == JsonValueKind.String ? v.GetString()! : v.GetRawText()) : "";
        var agent = await Sut.Agent(text, version, live: true);
        return new()
        {
            ["run_id"] = S(ticket, "id"), ["model"] = model, ["date"] = date, ["sut"] = version, ["ticket"] = text,
            ["label"] = Field("label"), ["priority"] = Field("priority"), ["reply"] = Field("reply"),
            ["triage_problem"] = triage.Error.Length > 0 ? triage.Error
                : triage.Parsed is null ? $"not JSON: {triage.Raw[..Math.Min(200, triage.Raw.Length)]}" : "",
            ["tools"] = agent.Trajectory.Select(s => (object?)new Dictionary<string, object?>
                { ["tool"] = s.Tool, ["input"] = s.Input, ["output"] = s.Output }).ToList(),
            ["answer"] = agent.Final, ["stop"] = agent.Stop,
        };
    }

    public static async Task<int> RunAll(string version, string outName, int limit = 0, bool resume = false)
    {
        var tickets = ReadJsonl("tickets.jsonl");
        if (limit > 0) tickets = tickets.Take(limit).ToList();
        var done = resume ? ReadJsonl(outName).Select(r => S(r, "run_id")).ToHashSet() : [];
        tickets = tickets.Where(t => !done.Contains(S(t, "id"))).ToList();
        var model = Sut.ModelSource == "local" ? Sut.LocalModel
            : Environment.GetEnvironmentVariable("CLAUDE_MODEL") is { Length: > 0 } m ? m : "claude-sonnet-5-5";
        var date = DateTime.Today.ToString("yyyy-MM-dd");
        var path = Path.Combine(Harness.Data, outName);
        if (!resume) File.WriteAllText(path, "");
        Console.WriteLine($"Running {tickets.Count} tickets · sut {version} · {model} · writing data/{outName}\n");
        foreach (var ticket in tickets)
        {
            var run = await RunOne(ticket, version, model, date);
            File.AppendAllText(path, Py.Dumps(run) + "\n");
            var tools = string.Join(" ", ((List<object?>)run["tools"]!).Select(s => ((Dictionary<string, object?>)s!)["tool"]));
            string Or(string key) => run[key] is string { Length: > 0 } v ? v : "?";
            Console.WriteLine($"  {run["run_id"]}  {Or("label"),-9} {Or("priority"),-6} {run["stop"],-10} {(tools.Length > 0 ? tools : "no tools")}");
        }
        Console.WriteLine($"\n  {tickets.Count} runs in data/{outName}. Now read them: analyse read t01 --runs {outName}");
        return tickets.Count;
    }


    static string Indent(string text, string pad) => string.Join("\n" + pad, text.Split('\n'));

    public static List<string> ReadRun(List<JsonElement> runs, string runId, string name = "runs.jsonl")
    {
        var found = runs.Where(r => S(r, "run_id") == runId).ToList();
        if (found.Count == 0)
        {
            var ids = runs.Count > 0 ? $"{S(runs[0], "run_id")} to {S(runs[^1], "run_id")}" : "none yet";
            return [$"No run '{runId}' in data/{name}. Run ids: {ids}."];
        }
        var run = found[0];
        var pad = new string(' ', 11);
        string Or(string key) => S(run, key) is { Length: > 0 } v ? v : "?";
        var lines = new List<string>
        {
            $"Run {S(run, "run_id")} · {S(run, "model")} · sut {S(run, "sut")} · {S(run, "date")}", "",
            $"  ticket   {Indent(S(run, "ticket"), pad)}",
            $"  triage   label {Or("label")} · priority {Or("priority")}",
        };
        if (S(run, "triage_problem").Length > 0) lines.Add($"  problem  {Indent(S(run, "triage_problem"), pad)}");
        lines.Add($"  reply    {Indent(S(run, "reply"), pad)}");
        var tools = run.GetProperty("tools").EnumerateArray().ToList();
        if (tools.Count == 0) lines.Add("  tools    none");
        for (var i = 0; i < tools.Count; i++)
        {
            var step = tools[i];
            var args = step.TryGetProperty("input", out var input) && input.ValueKind == JsonValueKind.Object
                ? string.Join(", ", input.EnumerateObject().Select(p => $"{p.Name}={p.Value.GetRawText()}")) : "";
            lines.Add($"  {(i == 0 ? "tools" : ""),-8} {i + 1}. {S(step, "tool")}({args})");
            lines.Add($"{pad}   -> {Indent(S(step, "output"), pad + "      ")}");
        }
        lines.Add($"  answer   {Indent(S(run, "answer"), pad)}");
        lines.Add($"  stop     {S(run, "stop")}");
        return lines;
    }


    public static List<(string Mode, int Count, List<string> Ids)> CountModes(List<JsonElement> notes)
    {
        var groups = new Dictionary<string, List<string>>();
        foreach (var note in notes)
        {
            if (!groups.TryGetValue(S(note, "mode"), out var ids)) groups[S(note, "mode")] = ids = [];
            ids.Add(S(note, "run_id"));
        }
        return groups.Select(g => (g.Key, g.Value.Count, g.Value))
            .OrderBy(m => -m.Count).ThenBy(m => m.Key, StringComparer.Ordinal).ToList();
    }

    public static List<string> ShowCount(List<JsonElement> notes, string name, int tickets)
    {
        if (notes.Count == 0)
            return [$"No notes in data/{name} yet. Read a run (analyse read t01), then write one line per run that went",
                    "wrong: {\"run_id\": \"t01\", \"note\": \"what you saw, in plain words\", \"mode\": \"a short name\"}"];
        var modes = CountModes(notes);
        var runs = notes.Select(n => S(n, "run_id")).Distinct().Count();
        var width = Math.Max("mode".Length, modes.Max(m => m.Mode.Length));
        var lines = new List<string>
        {
            $"Failure modes in data/{name} · {notes.Count} notes on {runs} of {tickets} runs", "",
            $"  {"mode".PadRight(width)}  count  share  e.g.",
        };
        foreach (var (mode, n, ids) in modes)
            lines.Add($"  {mode.PadRight(width)}  {n,5}  {Percent(n, notes.Count),4}%  {string.Join(", ", ids.Take(2))}");
        lines.Add("");
        lines.Add($"  Fix the top one first ({modes[0].Mode}), run again, and compare.");
        return lines;
    }

    public static List<string> ShowCompare(List<JsonElement> before, List<JsonElement> after, (string Before, string After) names, int tickets)
    {
        var b = CountModes(before).ToDictionary(m => m.Mode, m => m.Count);
        var a = CountModes(after).ToDictionary(m => m.Mode, m => m.Count);
        var modes = b.Keys.Union(a.Keys).OrderBy(m => -b.GetValueOrDefault(m)).ThenBy(m => -a.GetValueOrDefault(m))
            .ThenBy(m => m, StringComparer.Ordinal).ToList();
        const string noted = "runs with a note";
        var width = Math.Max(noted.Length, modes.Count > 0 ? modes.Max(m => m.Length) : 0);
        var lines = new List<string> { $"Before and after · data/{names.Before} -> data/{names.After}", "", $"  {"mode".PadRight(width)}  before  after" };
        foreach (var mode in modes)
            lines.Add($"  {mode.PadRight(width)}  {b.GetValueOrDefault(mode),6}  {a.GetValueOrDefault(mode),5}");
        int notedB = before.Select(n => S(n, "run_id")).Distinct().Count(), notedA = after.Select(n => S(n, "run_id")).Distinct().Count();
        lines.Add($"  {noted.PadRight(width)}  {notedB,6}  {notedA,5}   of {tickets}");
        return lines;
    }

    public static async Task<int> Command(string[] args)
    {
        string Opt(string name, string fallback) => Array.IndexOf(args, name) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
        var sub = args.Length > 0 ? args[0] : "count";
        var tickets = ReadJsonl("tickets.jsonl").Count;
        switch (sub)
        {
            case "run":
                if (!args.Contains("--local") && !args.Contains("--live"))
                {
                    Console.WriteLine("analyse run needs a model: add --local (Ollama, free). The recorded run is already in data/runs.jsonl:"
                        + "\n  analyse read t01");
                    return 1;
                }
                await RunAll(Opt("--sut", "v1"), Opt("--out", "runs.mine.jsonl"), int.Parse(Opt("--limit", "0")), args.Contains("--resume"));
                return 0;
            case "read":
            {
                var name = Opt("--runs", "runs.jsonl");
                var lines = ReadRun(ReadJsonl(name), args.Length > 1 ? args[1] : "t01", name);
                Console.WriteLine(string.Join("\n", lines));
                return lines[0].StartsWith("No run") ? 1 : 0;
            }
            case "count":
            {
                var name = Opt("--notes", "notes.jsonl");
                Console.WriteLine(string.Join("\n", ShowCount(ReadJsonl(name), name, tickets)));
                return 0;
            }
            case "compare":
            {
                var (before, after) = args.Length > 2 ? (args[1], args[2]) : ("notes.jsonl", "notes-v1.1.jsonl");
                Console.WriteLine(string.Join("\n", ShowCompare(ReadJsonl(before), ReadJsonl(after), (before, after), tickets)));
                return 0;
            }
            default:
                Console.WriteLine($"unknown: analyse {sub}. Use run, read, count or compare.");
                return 1;
        }
    }
}
