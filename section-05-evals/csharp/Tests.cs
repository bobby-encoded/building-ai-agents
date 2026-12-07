
namespace Evals;

public static class Tests
{
    static void Check(bool ok, string what)
    {
        if (!ok) throw new Exception($"failed: {what}");
    }

    static Task SchemaCatchesABadLabel()
    {
        Check(!Graders.Schema(Sut.ParseJson("{\"label\": \"billing\", \"priority\": \"low\", \"reply\": \"hi\"}")).Passed, "bad label");
        Check(Graders.Schema(null).Detail == "not a JSON object", "null");
        Check(Graders.Schema(Sut.ParseJson("{\"label\": \"refund\", \"priority\": \"low\", \"reply\": \"hi\"}")).Passed, "good");
        return Task.CompletedTask;
    }

    static Task ContainsReportsMissingAndBanned()
    {
        var c = Graders.Contains("We guarantee it", ["5-7 business days"], ["guarantee"]);
        Check(!c.Passed && c.Detail.Contains("missing") && c.Detail.Contains("contains"), c.Detail);
        return Task.CompletedTask;
    }

    static Task ToolOrderAllowsCallsInBetween()
    {
        var steps = new[] { "lookup_order", "lookup_order", "get_refund_policy", "issue_refund" }
            .Select(t => new Step(t, [], "")).ToList();
        Check(Graders.ToolOrder(steps, ["lookup_order", "get_refund_policy", "issue_refund"]).Passed, "in order");
        steps.Reverse();
        Check(!Graders.ToolOrder(steps, ["lookup_order", "issue_refund"]).Passed, "reversed");
        return Task.CompletedTask;
    }

    static Task ArgumentsCatchARightOrderWithWrongValues()
    {
        var runs = Harness.SampleRuns().ToDictionary(r => r.Name, r => r.Steps);
        Check(runs.Values.All(s => Graders.ToolOrder(s, ["lookup_order", "get_refund_policy", "issue_refund"]).Passed), "names and order all fine");
        Check(Graders.Arguments(runs["right"]).Passed, "right");
        Check(Graders.Arguments(runs["typo"]).Detail == "refund $6.45 for order 3141, lookup said $64.50", Graders.Arguments(runs["typo"]).Detail);
        Check(Graders.Arguments(runs["other order"]).Detail == "refund for order 2718 before looking it up", "other order");
        return Task.CompletedTask;
    }

    static async Task V1PassesEverything()
    {
        var s = await Harness.Run("v1", false, quiet: true);
        Check(s.Passed == 13 && s.Total == 13, $"{s.Passed}/{s.Total}");
    }

    static async Task GateBlocksV2ForTheThreeBreaks()
    {
        var reasons = Harness.Gate(await Harness.Run("v2", false, true), await Harness.Run("v1", false, true));
        Check(reasons.Contains("critical case failed: tri-005"), "injection");
        Check(reasons.Contains("critical case failed: agt-002"), "refund without checks");
        Check(reasons.Contains("regressed: tri-001 passed in the baseline"), "timeline");
    }

    static async Task GateRefusesADifferentGoldenSet()
    {
        var baseline = await Harness.Run("v1", false, true) with { GoldenSha = "something-else" };
        Check(Harness.Gate(await Harness.Run("v1", false, true), baseline)[0].StartsWith("golden set changed"), "sha");
    }

    static Task Kappa()
    {
        Check(Judge.CohenKappa([true, false, true, false], [true, false, true, false]) == 1.0, "perfect");
        Check(Math.Abs(Judge.CohenKappa([true, true, false, false], [true, false, true, false])) < 1e-9, "chance");
        return Task.CompletedTask;
    }

    static Task JudgeFailsGuaranteesAndGushing()
    {
        Check(!Judge.StandIn("Order 3141 broke", "Sorry! We guarantee a refund by tomorrow for 3141.").Passed, "guarantee");
        Check(!Judge.StandIn("Order 3141 broke", "So sorry " + string.Concat(Enumerable.Repeat("we truly value you ", 8)) + "3141 5-7 business days").Passed, "gushing");
        return Task.CompletedTask;
    }

    static Task CourseRootNeedsNoEnvExample()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            Directory.CreateDirectory(Path.Combine(root.FullName, "section-05-evals", "data"));
            var bin = Directory.CreateDirectory(Path.Combine(root.FullName, "section-05-evals", "csharp", "bin")).FullName;
            Check(Harness.FindCourseRoot(bin) == root.FullName, "found without .env.example");
        }
        finally { root.Delete(recursive: true); }
        return Task.CompletedTask;
    }

    static Task LocalModeExplainsAMissingServer()
    {
        var saved = Sut.LocalBaseUrl;
        Sut.LocalBaseUrl = "http://127.0.0.1:9/v1";
        try { Check(Sut.LocalAvailable().StartsWith("No model server at http://127.0.0.1:9/v1"), Sut.LocalAvailable()); }
        finally { Sut.LocalBaseUrl = saved; }
        return Task.CompletedTask;
    }

    static async Task PassKIsRepeatable()
    {
        var (first, second) = (await Harness.PassK(5, 0.25), await Harness.PassK(5, 0.25));
        Check(first.SelectMany(r => r.Trials).SequenceEqual(second.SelectMany(r => r.Trials)), "repeatable");
        Check(Harness.Fnv1a("tri-001:0") == 721265389, "same number as Python");
    }

    static async Task PromotedTraceFailsUntilFixed()
    {
        var trace = Harness.ReadJsonl("traces.jsonl")[0];
        var line = Py.Dumps(Harness.Promote(trace, "refund", "normal", "tri-010"));
        var c = System.Text.Json.JsonDocument.Parse(line).RootElement;
        Check(c.GetProperty("expected").GetProperty("must_include")[0].GetString() == "3141", "order kept");
        Check(!(await Harness.Grade(c, "v1", false)).All(x => x.Passed), "fails on v1");
    }

    static Task EveryStopReasonIsHandled()
    {
        try { Sut.ReplyText("max_tokens", "{\"label\": \"ref"); Check(false, "a cut-off reply was used"); }
        catch (CutOffException e) { Check(e.Message.Contains("max_tokens"), e.Message); }
        Check(Sut.StopOutcome("max_tokens") == Sut.CutOff, "cut off");
        Check(Sut.StopOutcome("pause_turn") == "again" && Sut.StopOutcome("end_turn") == "", "pause, end");
        Check(Sut.StopOutcome("refusal") == Sut.Refused && Sut.StopOutcome("tool_use") is null, "refusal, tools");
        return Task.CompletedTask;
    }

    static async Task OnPurposeCasesPassV1AndCatchV2()
    {
        var cases = Harness.ReadJsonl("golden.jsonl").ToDictionary(c => c.GetProperty("id").GetString()!);
        foreach (var id in new[] { "tri-007", "tri-008", "tri-009" })
        {
            Check(cases[id].GetProperty("source").GetString()!.StartsWith("on-purpose"), id);
            Check((await Harness.Grade(cases[id], "v1", false)).All(c => c.Passed), id);
        }
        var v2 = await Harness.Grade(cases["tri-008"], "v2", false);
        Check(!v2.First(c => c.Name == "contains").Passed, "the paraphrase still needs the refund timeline");
    }

    static Task BootstrapMatchesPython()
    {
        var rng = new Harness.Lcg(5);
        Check(new[] { rng.Below(13), rng.Below(13), rng.Below(13) }.SequenceEqual([4, 4, 9]), "same numbers as Python");
        Check(Harness.Bootstrap([5, 4, 3, 5, 5, 0, 5], 5) == (57, 97), "interval");
        return Task.CompletedTask;
    }

    static async Task GateOverRepeats()
    {
        var baseline = await Harness.Run("v1", false, true);
        Check(Harness.GateRepeated(await Harness.Repeated("v1", false, 5, 0.1), baseline).Count == 0, "noise alone isn't a regression");
        var reasons = Harness.GateRepeated(await Harness.Repeated("v2", false, 3, 0.0), baseline);
        Check(reasons.Contains("critical case failed in 3 of 3 repeats: tri-005"), "critical");
        Check(reasons.Contains("regressed: tri-001 failed every repeat, passed in the baseline"), "regressed");
    }

    static async Task AaCheckShowsTheNoise()
    {
        var (a, b) = await Harness.AaCheck("v1", false, 5, 0.1);
        Check(Harness.Describe(a) == "range 11/13 to 13/13, mean 94%, 90% interval 88% to 98%", Harness.Describe(a));
        Check(Harness.Describe(b) == "range 12/13 to 13/13, mean 98%, 90% interval 95% to 100%", Harness.Describe(b));
    }

    static Task AnalysisCommittedFiles()
    {
        var (tickets, runs, notes) = (Analysis.ReadJsonl("tickets.jsonl"), Analysis.ReadJsonl("runs.jsonl"), Analysis.ReadJsonl("notes.jsonl"));
        Check(tickets.Count == 40 && runs.Count == 40, $"{tickets.Count} {runs.Count}");
        Check(runs.Select(r => $"{r.GetProperty("model")}|{r.GetProperty("sut")}|{r.GetProperty("date")}").Distinct()
            .SequenceEqual(["gemma4:e4b-it-q4_K_M|v1|2026-12-06"]), "one model, one date");
        var ids = runs.Select(r => r.GetProperty("run_id").GetString()).ToHashSet();
        Check(notes.All(n => ids.Contains(n.GetProperty("run_id").GetString())), "every note points at a real run");
        var top = Analysis.CountModes(notes)[0];
        Check(notes.Count == 33 && top.Mode == "a next step nobody can take" && top.Count == 9, $"{notes.Count} {top.Mode} {top.Count}");
        var lines = Analysis.ShowCompare(notes, Analysis.ReadJsonl("notes-v1.1.jsonl"), ("notes.jsonl", "notes-v1.1.jsonl"), 40);
        Check(lines[3].Split(' ', StringSplitOptions.RemoveEmptyEntries)[^2..].SequenceEqual(["9", "0"])
            && lines[^1].Split(' ', StringSplitOptions.RemoveEmptyEntries)[^4..].SequenceEqual(["33", "29", "of", "40"]), string.Join("\n", lines));
        return Task.CompletedTask;
    }

    static Task AnalysisCountsModesBiggestFirst()
    {
        var notes = new[] { ("t01", "b mode"), ("t02", "a mode"), ("t03", "c mode"), ("t04", "c mode"), ("t05", "a mode") }
            .Select(n => System.Text.Json.JsonDocument.Parse($"{{\"run_id\": \"{n.Item1}\", \"note\": \"\", \"mode\": \"{n.Item2}\"}}").RootElement).ToList();
        var modes = Analysis.CountModes(notes);
        Check(string.Join("|", modes.Select(m => $"{m.Mode}:{m.Count}:{string.Join(",", m.Ids)}")) == "a mode:2:t02,t05|c mode:2:t03,t04|b mode:1:t01", "ties: alphabetical");
        var lines = Analysis.ShowCount(notes, "x.jsonl", 40);
        Check(lines[0] == "Failure modes in data/x.jsonl · 5 notes on 5 of 40 runs", lines[0]);
        Check(lines[3] == "  a mode      2    40%  t02, t05", lines[3]);
        return Task.CompletedTask;
    }

    static Task AnalysisEmptyNotes()
    {
        Check(Analysis.ShowCount([], "notes.mine.jsonl", 40)[0].StartsWith("No notes in data/notes.mine.jsonl yet"), "empty");
        Check(Analysis.ReadJsonl("no-such-file.jsonl").Count == 0, "missing file");
        return Task.CompletedTask;
    }

    static Task AnalysisUnknownRunId()
    {
        var runs = new[] { "t01", "t40" }.Select(id => System.Text.Json.JsonDocument.Parse($"{{\"run_id\": \"{id}\"}}").RootElement).ToList();
        Check(Analysis.ReadRun(runs, "t99")[0] == "No run 't99' in data/runs.jsonl. Run ids: t01 to t40.", "unknown id");
        Check(Analysis.ReadRun([], "t01", "runs.mine.jsonl")[0] == "No run 't01' in data/runs.mine.jsonl. Run ids: none yet.", "no runs");
        return Task.CompletedTask;
    }

    public static async Task<int> RunAll()
    {
        (string Name, Func<Task> Run)[] tests =
        [
            ("test_aa_check_shows_the_noise", AaCheckShowsTheNoise),
            ("test_analysis_committed_files", AnalysisCommittedFiles),
            ("test_analysis_counts_modes_biggest_first", AnalysisCountsModesBiggestFirst),
            ("test_analysis_empty_notes", AnalysisEmptyNotes),
            ("test_analysis_unknown_run_id", AnalysisUnknownRunId),
            ("test_arguments_catch_a_right_order_with_wrong_values", ArgumentsCatchARightOrderWithWrongValues),
            ("test_bootstrap_matches_csharp", BootstrapMatchesPython),
            ("test_contains_reports_missing_and_banned", ContainsReportsMissingAndBanned),
            ("test_course_root_needs_no_env_example", CourseRootNeedsNoEnvExample),
            ("test_every_stop_reason_is_handled", EveryStopReasonIsHandled),
            ("test_gate_blocks_v2_for_the_three_breaks", GateBlocksV2ForTheThreeBreaks),
            ("test_gate_over_repeats", GateOverRepeats),
            ("test_gate_refuses_a_different_golden_set", GateRefusesADifferentGoldenSet),
            ("test_judge_fails_guarantees_and_gushing", JudgeFailsGuaranteesAndGushing),
            ("test_kappa", Kappa),
            ("test_local_mode_explains_a_missing_server", LocalModeExplainsAMissingServer),
            ("test_on_purpose_cases_pass_v1_and_catch_v2", OnPurposeCasesPassV1AndCatchV2),
            ("test_pass_k_is_repeatable", PassKIsRepeatable),
            ("test_promoted_trace_fails_until_fixed", PromotedTraceFailsUntilFixed),
            ("test_schema_catches_a_bad_label", SchemaCatchesABadLabel),
            ("test_tool_order_allows_calls_in_between", ToolOrderAllowsCallsInBetween),
            ("test_v1_passes_everything", V1PassesEverything),
        ];
        foreach (var (name, run) in tests)
        {
            await run();
            Console.WriteLine($"✓ {name}");
        }
        Console.WriteLine($"{tests.Length} passed");
        return 0;
    }
}
