
using System.Text.Json;
using Evals;
using LlmGateway;

namespace Labs;

public sealed record Answer(string Text, int InputTokens, int OutputTokens, string Stop);

public sealed class Model(string kind)
{
    public string Kind { get; } = kind;

    public string Name { get; } = kind switch
    {
        "offline" => "offline stand-in",
        "local" => AgentLoop.LocalModel.Model,
        _ => LlmGateway.Models.Fast,
    };

    public async Task<Answer> Ask(string system, string user)
    {
        if (Kind == "local")
        {
            var reply = await new AgentLoop.LocalModel().Create(system, [new AgentLoop.Turn("user", user)], []);
            return new Answer(reply.Text, reply.Usage.InputTokens, reply.Usage.OutputTokens, reply.StopReason ?? "");
        }
        if (Kind == "live")
        {
            var (liveText, tokensIn, tokensOut) = await Sut.AskClaudeCounted(system, user, fast: true);
            return new Answer(liveText, (int)tokensIn, (int)tokensOut, "end_turn");
        }
        var text = Sut.OfflineTriage(user, "v1");
        return new Answer(text, Sut.EstimateTokens(system + user), Sut.EstimateTokens(text), "end_turn");
    }
}

public static class Kit
{
    public static readonly string Root = Harness.FindCourseRoot(AppContext.BaseDirectory, Directory.GetCurrentDirectory())
        ?? throw new InvalidOperationException("can't find the course folder (the one that holds section-05-evals)");

    static Kit()
    {
        LoadEnv(Root);
        Harness.Data = Path.Combine(Root, "section-05-evals", "data");
    }


    public static void LoadEnv(string root)
    {
        var before = AppContext.GetData("APP_CONTEXT_BASE_DIRECTORY");
        AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY", Path.Combine(root, "section-09-cost-and-reliability") + Path.DirectorySeparatorChar);
        try { DotEnv.Load(); }
        finally { AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY", before); }
    }

    public static string Mode(string[] args) => args.Contains("--local") ? "local" : args.Contains("--live") ? "live" : "offline";

    public static string ModeLine(string kind) => kind switch
    {
        "offline" => "mode: offline stand-in",
        "local" => $"mode: local model: {Model(kind).Name}",
        _ => $"mode: live: {Model(kind).Name}",
    };

    public static string Check(string kind) => kind switch
    {
        "local" => AgentLoop.LocalModel.Available(),
        "live" when string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY")) =>
            "--live needs ANTHROPIC_API_KEY (in the repo-root .env), or use --local for a local model",
        _ => "",
    };


    public static List<JsonElement> Golden() => Harness.ReadJsonl("golden.jsonl");

    public static List<JsonElement> Tickets() => Harness.ReadJsonl("tickets.jsonl");

    public static List<(string Question, List<string> Expected)> RagGolden(string? split = null) =>
        RagCitations.Evaluate.LoadGolden(Path.Combine(Root, "section-03-rag", "golden.json"), split);


    public static Model Model(string kind) => new(kind);


    static bool Live(string kind)
    {
        Sut.ModelSource = kind == "local" ? "local" : "claude";
        return kind != "offline";
    }

    public static Task<List<Evals.Check>> Grade(JsonElement c, string kind, int trial = 0, string version = "v1") =>
        Harness.Grade(c, version, Live(kind), trial);

    public static Task<List<Summary>> Repeat(string kind, int n, string version = "v1") => Harness.Repeated(version, Live(kind), n, 0.0);

    public static string Describe(List<Summary> runs) => Harness.Describe(runs);

    public static (int Low, int High) Bootstrap(List<int> passes, int repeats) => Harness.Bootstrap(passes, repeats);

    public static int Percent(int part, int whole) => Harness.Percent(part, whole);


    public static double Cost(string model, int inputTokens, int outputTokens) =>
        Pricing.CostUsd(model, new LlmUsage(inputTokens, outputTokens));


    public static List<string> Table(IReadOnlyList<string> columns, IEnumerable<IReadOnlyList<object>> rows)
    {
        var cells = new List<List<string>> { columns.ToList() };
        cells.AddRange(rows.Select(row => row.Select(c => Convert.ToString(c, System.Globalization.CultureInfo.InvariantCulture) ?? "").ToList()));
        var widths = Enumerable.Range(0, columns.Count).Select(i => cells.Max(row => row[i].Length)).ToList();
        string Line(List<string> row) =>
            ("  " + string.Join("  ", row.Select((c, i) => i == 0 ? c.PadRight(widths[i]) : c.PadLeft(widths[i])))).TrimEnd();
        var lines = new List<string> { Line(cells[0]), Line(widths.Select(w => new string('-', w)).ToList()) };
        lines.AddRange(cells.Skip(1).Select(Line));
        return lines;
    }
}
