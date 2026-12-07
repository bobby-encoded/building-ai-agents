
using System.Text.Json;
using Evals;
using LlmGateway;
using Labs;

Console.OutputEncoding = System.Text.Encoding.UTF8;

var tests = new (string Name, Func<Task> Run)[]
{
    ("cost_is_section_9s_price_table", CostIsSection9sPriceTable),
    ("env_file_never_overrides_the_shell_and_skips_empty_values", EnvFileNeverOverridesTheShell),
    ("golden_and_tickets_are_section_5s_files", GoldenAndTicketsAreSection5sFiles),
    ("grade_is_section_5s_grade", GradeIsSection5sGrade),
    ("live_says_what_it_needs_without_a_key", LiveSaysWhatItNeeds),
    ("local_model_is_section_1s_adapter", LocalModelIsSection1sAdapter),
    ("offline_is_the_default_even_with_a_key_set", OfflineIsTheDefault),
    ("offline_model_is_section_5s_stand_in", OfflineModelIsSection5sStandIn),
    ("rag_golden_is_section_3s_loader", RagGoldenIsSection3sLoader),
    ("repeat_describe_and_bootstrap_are_section_5s", RepeatDescribeAndBootstrap),
    ("table_fits_each_column_to_its_widest_cell", TableFitsEachColumn),
};
foreach (var (name, run) in tests)
{
    await run();
    Console.WriteLine($"✓ test_{name}");
}
Console.WriteLine($"{tests.Length} passed");
return 0;

static void Check(bool ok, string what)
{
    if (!ok) throw new Exception($"failed: {what}");
}

static Task GoldenAndTicketsAreSection5sFiles()
{
    _ = Kit.Root;
    Check(Kit.Golden().Select(e => e.GetRawText()).SequenceEqual(Harness.ReadJsonl("golden.jsonl").Select(e => e.GetRawText())), "golden");
    Check(Kit.Golden().Count == 13 && Kit.Tickets().Count == 40, "counts");
    return Task.CompletedTask;
}

static Task RagGoldenIsSection3sLoader()
{
    var want = RagCitations.Evaluate.LoadGolden(Path.Combine(Kit.Root, "section-03-rag", "golden.json"));
    var got = Kit.RagGolden();
    Check(got.Count == want.Count && got.Zip(want).All(p => p.First.Question == p.Second.Question
        && p.First.Expected.SequenceEqual(p.Second.Expected)), "same rows");
    Check(Kit.RagGolden("held_out").Count == 5 && Kit.RagGolden("dev").Count == 16, "splits");
    return Task.CompletedTask;
}

static async Task OfflineModelIsSection5sStandIn()
{
    string system = Sut.TriagePrompt["v1"], ticket = "Order 3141 arrived cracked, I'd like a refund.";
    var answer = await Kit.Model("offline").Ask(system, ticket);
    Check(answer.Text == Sut.OfflineTriage(ticket, "v1"), "text");
    Check(answer.InputTokens == Sut.EstimateTokens(system + ticket), "input tokens");
    Check(answer.OutputTokens == Sut.EstimateTokens(answer.Text) && answer.Stop == "end_turn", "output tokens");
}

static Task LocalModelIsSection1sAdapter()
{
    Check(Kit.Model("local").Name == AgentLoop.LocalModel.Model, "name");
    Check(Kit.Check("offline") == "", "offline needs nothing");
    return Task.CompletedTask;
}

static async Task GradeIsSection5sGrade()
{
    foreach (var c in Kit.Golden())
    {
        var want = await Harness.Grade(c, "v2", false, 0);
        var got = await Kit.Grade(c, "offline", version: "v2");
        Check(got.SequenceEqual(want), c.GetProperty("id").GetString()!);
    }
}

static async Task RepeatDescribeAndBootstrap()
{
    var runs = await Kit.Repeat("offline", 3, "v2");
    var want = await Harness.Repeated("v2", false, 3, 0.0);
    Check(runs.Zip(want).All(p => p.First.Passed == p.Second.Passed && p.First.Cases.SequenceEqual(p.Second.Cases)
        && p.First.CriticalFailures.SequenceEqual(p.Second.CriticalFailures)), "runs");
    Check(Kit.Describe(runs) == Harness.Describe(want), "describe");
    Check(Kit.Bootstrap([3, 2, 0, 3], 3) == Harness.Bootstrap([3, 2, 0, 3], 3), "bootstrap");
    Check(Kit.Percent(1, 3) == Harness.Percent(1, 3) && Kit.Percent(1, 3) == 33, "percent");
}

static Task CostIsSection9sPriceTable()
{
    Check(Kit.Cost("claude-haiku-5-5", 1000, 200) == Pricing.CostUsd("claude-haiku-5-5", new LlmUsage(1000, 200)), "same");
    Check(Math.Abs(Kit.Cost("claude-haiku-5-5", 1000, 200) - 0.0002) < 1e-12, "value");
    Check(Kit.Cost("a-model-not-in-the-table", 1_000_000, 0) == 2.00, "unknown models price as Sonnet");
    return Task.CompletedTask;
}

static Task EnvFileNeverOverridesTheShell()
{
    string[] names = ["LAB_EMPTY", "LAB_FILE", "LAB_SHELL"];
    var saved = names.ToDictionary(n => n, Environment.GetEnvironmentVariable);
    foreach (var n in names) Environment.SetEnvironmentVariable(n, null);
    Environment.SetEnvironmentVariable("LAB_SHELL", "from the shell");
    var folder = Directory.CreateTempSubdirectory().FullName;
    try
    {
        File.WriteAllText(Path.Combine(folder, ".env"), "# a comment\nLAB_EMPTY=\nLAB_FILE=from the file\nLAB_SHELL=from the file\n");
        Kit.LoadEnv(folder);
        Check(Environment.GetEnvironmentVariable("LAB_EMPTY") is null, "empty value skipped");
        Check(Environment.GetEnvironmentVariable("LAB_FILE") == "from the file", "file value read");
        Check(Environment.GetEnvironmentVariable("LAB_SHELL") == "from the shell", "shell wins");
        Check(AppContext.BaseDirectory != Path.Combine(folder, "section-09-cost-and-reliability") + Path.DirectorySeparatorChar, "app folder put back");
    }
    finally
    {
        Directory.Delete(folder, true);
        foreach (var (n, v) in saved) Environment.SetEnvironmentVariable(n, v);
    }
    return Task.CompletedTask;
}

static Task OfflineIsTheDefault()
{
    var saved = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");
    Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", "sk-not-a-real-key");
    try
    {
        Check(Kit.Mode([]) == "offline" && Kit.Mode(["--repeat", "3"]) == "offline", "offline by default");
        Check(Kit.ModeLine(Kit.Mode([])) == "mode: offline stand-in", "mode line");
        Check(Kit.Mode(["--local"]) == "local" && Kit.Mode(["--live"]) == "live", "flags");
        Check(Kit.ModeLine("local").StartsWith("mode: local model: "), "local line");
    }
    finally { Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", saved); }
    return Task.CompletedTask;
}

static Task LiveSaysWhatItNeeds()
{
    var saved = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");
    Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", null);
    try { Check(Kit.Check("live").Contains("ANTHROPIC_API_KEY"), "says what it needs"); }
    finally { Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", saved); }
    return Task.CompletedTask;
}

static Task TableFitsEachColumn()
{
    var lines = Kit.Table(["case", "tokens", "cost"], [["tri-001", 168, "$0.000038"], ["agt-4", 9, "$0"]]);
    Check(lines.SequenceEqual(["  case     tokens       cost",
                               "  -------  ------  ---------",
                               "  tri-001     168  $0.000038",
                               "  agt-4         9         $0"]), string.Join("\n", lines));
    Check(Kit.Table(["a"], []).SequenceEqual(["  a", "  -"]), "no rows");
    return Task.CompletedTask;
}
