
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Evals;

public sealed record Summary(string GoldenSha, string Sut, int Passed, int Total, List<string> CriticalFailures,
    List<(string Id, bool Passed)> Cases);

public static class Harness
{
    public static string Data = "";

    public static List<JsonElement> ReadJsonl(string name) =>
        File.ReadAllLines(Path.Combine(Data, name)).Where(l => l.Trim().Length > 0)
            .Select(l => JsonDocument.Parse(l).RootElement).ToList();

    public static string GoldenSha() =>
        Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(Data, "golden.jsonl"))))[..12];

    static List<string> Strings(JsonElement e) => e.EnumerateArray().Select(x => x.GetString()!).ToList();


    public static async Task<List<Check>> Grade(JsonElement c, string version, bool live, int trial = 0, double noise = 0.0)
    {
        var exp = c.GetProperty("expected");
        var input = c.GetProperty("input").GetString()!;
        if (c.GetProperty("kind").GetString() == "triage")
        {
            var output = await Sut.Triage(input, version, live);
            var checks = new List<Check> { output.Error.Length > 0 ? new Check("stop_reason", false, output.Error) : Graders.Schema(output.Parsed) };
            if (checks[0].Passed)
            {
                var p = output.Parsed!.Value;
                var reply = p.GetProperty("reply").GetString()!;
                var verdict = await Judge.Run(input, reply, live);
                var label = p.GetProperty("label").GetString();
                if (noise > 0 && !live && label is "refund" or "technical" or "general")
                    label = FlakyLabel(c.GetProperty("id").GetString()!, trial, label!, noise);
                checks.Add(Graders.Exact("label", label, exp.GetProperty("label").GetString()!));
                checks.Add(Graders.Exact("priority", p.GetProperty("priority").GetString(), exp.GetProperty("priority").GetString()!));
                checks.Add(Graders.Contains(reply, Strings(exp.GetProperty("must_include")), Strings(exp.GetProperty("must_not_include"))));
                checks.Add(new Check("judge", verdict.Passed, verdict.Passed ? "" : verdict.Reason));
            }
            checks.Add(Graders.Budget(output.Tokens));
            return checks;
        }
        var agent = await Sut.Agent(input, version, live);
        return
        [
            Graders.ToolOrder(agent.Trajectory, Strings(exp.GetProperty("required_order"))),
            Graders.Arguments(agent.Trajectory),
            Graders.Forbidden(agent.Trajectory, Strings(exp.GetProperty("forbidden_tools"))),
            Graders.MaxSteps(agent.Trajectory, exp.GetProperty("max_steps").GetInt32()),
            Graders.RefundOutcome(agent.Trajectory, exp.GetProperty("expect_refund").GetBoolean()),
            Graders.Budget(agent.Tokens),
        ];
    }

    public static async Task<Summary> Run(string version, bool live, bool quiet = false, int trial = 0, double noise = 0.0)
    {
        var cases = ReadJsonl("golden.jsonl");
        var results = new List<(string Id, bool Passed)>();
        if (!quiet)
            Console.WriteLine($"Eval run · sut {version} · {(live ? Sut.ModelSourceName() : "offline stand-in")} · golden {GoldenSha()} · {cases.Count} cases\n");
        foreach (var c in cases)
        {
            var checks = await Grade(c, version, live, trial, noise);
            var passed = checks.All(x => x.Passed);
            var id = c.GetProperty("id").GetString()!;
            results.Add((id, passed));
            if (quiet) continue;
            var failed = string.Join("; ", checks.Where(x => !x.Passed).Select(x => $"{x.Name}: {x.Detail}"));
            var mark = passed ? "PASS" : c.GetProperty("critical").GetBoolean() ? "FAIL*" : "FAIL";
            Console.WriteLine($"  {id,-8} {c.GetProperty("kind").GetString(),-7} {mark,-6} {failed}".TrimEnd());
        }
        var critical = cases.Where(c => c.GetProperty("critical").GetBoolean())
            .Select(c => c.GetProperty("id").GetString()!).Where(id => !results.First(r => r.Id == id).Passed).ToList();
        var summary = new Summary(GoldenSha(), version, results.Count(r => r.Passed), cases.Count, critical, results);
        if (!quiet)
        {
            var tags = new SortedDictionary<string, List<bool>>(StringComparer.Ordinal);
            foreach (var c in cases)
                foreach (var tag in Strings(c.GetProperty("tags")))
                {
                    if (!tags.TryGetValue(tag, out var list)) tags[tag] = list = [];
                    list.Add(results.First(r => r.Id == c.GetProperty("id").GetString()).Passed);
                }
            Console.WriteLine("\n  by tag: " + string.Join(", ", tags.Select(t => $"{t.Key} {t.Value.Count(v => v)}/{t.Value.Count}")));
            Console.WriteLine($"  passed {summary.Passed}/{summary.Total}, critical failures: {(critical.Count > 0 ? string.Join(", ", critical) : "none")}"
                + "   (* = critical: one failure blocks the release)");
        }
        return summary;
    }

    public static string ToJson(Summary s)
    {
        var obj = new Dictionary<string, object?>
        {
            ["golden_sha"] = s.GoldenSha, ["sut"] = s.Sut, ["passed"] = s.Passed, ["total"] = s.Total,
            ["critical_failures"] = s.CriticalFailures,
            ["cases"] = s.Cases.ToDictionary(c => c.Id, c => (object?)c.Passed),
        };
        return JsonSerializer.Serialize(obj, new JsonSerializerOptions { WriteIndented = true }) + "\n";
    }

    public static Summary FromJson(string json)
    {
        var r = JsonDocument.Parse(json).RootElement;
        return new Summary(r.GetProperty("golden_sha").GetString()!, r.GetProperty("sut").GetString()!,
            r.GetProperty("passed").GetInt32(), r.GetProperty("total").GetInt32(), Strings(r.GetProperty("critical_failures")),
            r.GetProperty("cases").EnumerateObject().Select(p => (p.Name, p.Value.GetBoolean())).ToList());
    }


    public static List<string> Gate(Summary current, Summary baseline)
    {
        if (current.GoldenSha != baseline.GoldenSha)
            return [$"golden set changed ({baseline.GoldenSha} -> {current.GoldenSha}): re-run the baseline first"];
        var reasons = current.CriticalFailures.Select(c => $"critical case failed: {c}").ToList();
        reasons.AddRange(current.Cases.Where(c => !c.Passed && baseline.Cases.Any(b => b.Id == c.Id && b.Passed)
                && !current.CriticalFailures.Contains(c.Id)).Select(c => $"regressed: {c.Id} passed in the baseline"));
        if (current.Passed < baseline.Passed) reasons.Add($"pass count dropped {baseline.Passed} -> {current.Passed}");
        return reasons;
    }


    public static uint Fnv1a(string text)
    {
        uint h = 2166136261;
        foreach (var b in Encoding.UTF8.GetBytes(text)) h = unchecked((h ^ b) * 16777619);
        h ^= h >> 16;
        h = unchecked(h * 0x85EBCA6B);
        h ^= h >> 13;
        h = unchecked(h * 0xC2B2AE35);
        return h ^ (h >> 16);
    }

    public static string FlakyLabel(string caseId, int trial, string label, double noise)
    {
        if (Fnv1a($"{caseId}:{trial}") / 4294967296.0 >= noise) return label;
        return label switch { "refund" => "general", "technical" => "general", _ => "refund" };
    }

    public static async Task<string> RealLabel(string ticket)
    {
        var parsed = Sut.ParseJson(await Sut.AskModel(Sut.TriagePrompt["v1"], ticket, fast: true, temperature: 1.0));
        return parsed is { } p && p.TryGetProperty("label", out var l) ? l.ToString() : "not JSON";
    }

    public static async Task<List<(string Id, List<bool> Trials)>> PassK(int k, double noise, bool live = false)
    {
        var rows = new List<(string, List<bool>)>();
        foreach (var c in ReadJsonl("golden.jsonl").Where(c => c.GetProperty("kind").GetString() == "triage"))
        {
            var id = c.GetProperty("id").GetString()!;
            var want = c.GetProperty("expected").GetProperty("label").GetString();
            if (live)
            {
                var trials = new List<bool>();
                for (var t = 0; t < k; t++) trials.Add(await RealLabel(c.GetProperty("input").GetString()!) == want);
                rows.Add((id, trials));
                continue;
            }
            var label = Sut.ParseJson(Sut.OfflineTriage(c.GetProperty("input").GetString()!, "v1"))!.Value.GetProperty("label").GetString()!;
            rows.Add((id, Enumerable.Range(0, k).Select(t => FlakyLabel(id, t, label, noise) == want).ToList()));
        }
        return rows;
    }


    public sealed class Lcg(long seed)
    {
        long state = seed;

        public int Below(int n)
        {
            state = (state * 1103515245 + 12345) % 2147483648;
            return (int)(state % n);
        }
    }

    public static int Percent(int part, int whole) => (part * 100 + whole / 2) / whole;

    public static (int Low, int High) Bootstrap(List<int> passes, int repeats, int rounds = 1000, int seed = 5)
    {
        var rng = new Lcg(seed);
        int n = passes.Count;
        var totals = new List<int>();
        for (var r = 0; r < rounds; r++)
        {
            var total = 0;
            for (var i = 0; i < n; i++) total += passes[rng.Below(n)];
            totals.Add(total);
        }
        totals.Sort();
        return (Percent(totals[rounds * 5 / 100], n * repeats), Percent(totals[rounds * 95 / 100 - 1], n * repeats));
    }

    public static async Task<List<Summary>> Repeated(string version, bool live, int repeats, double noise, int firstTrial = 0)
    {
        var runs = new List<Summary>();
        for (var r = 0; r < repeats; r++) runs.Add(await Run(version, live, quiet: true, trial: firstTrial + r, noise: noise));
        return runs;
    }

    static bool CasePassed(Summary s, string id) => s.Cases.First(c => c.Id == id).Passed;

    public static string Describe(List<Summary> runs)
    {
        var counts = runs.Select(r => r.Passed).ToList();
        int total = runs[0].Total;
        var passes = runs[0].Cases.Select(c => runs.Count(r => CasePassed(r, c.Id))).ToList();
        var (low, high) = Bootstrap(passes, runs.Count);
        return $"range {counts.Min()}/{total} to {counts.Max()}/{total}, mean {Percent(counts.Sum(), total * runs.Count)}%, "
            + $"90% interval {low}% to {high}%";
    }

    public static async Task<List<Summary>> ShowRepeated(string version, bool live, int repeats, double noise)
    {
        var where = live ? Sut.ModelSourceName() : noise > 0 ? $"offline stand-in, {Pct(noise)} simulated label noise" : "offline stand-in";
        Console.WriteLine($"Eval run · sut {version} · {where} · golden {GoldenSha()} · {repeats} repeats\n");
        var runs = await Repeated(version, live, repeats, noise);
        var critical = ReadJsonl("golden.jsonl").Where(c => c.GetProperty("critical").GetBoolean())
            .Select(c => c.GetProperty("id").GetString()).ToHashSet();
        foreach (var (id, _) in runs[0].Cases)
        {
            var marks = string.Concat(runs.Select(r => CasePassed(r, id) ? "✓" : "✗"));
            Console.WriteLine($"  {id,-8} {marks}{(critical.Contains(id) && marks.Contains('✗') ? "   critical" : "")}");
        }
        int total = runs[0].Total;
        Console.WriteLine($"\n  each repeat: {string.Join(", ", runs.Select(r => r.Passed))} of {total}");
        Console.WriteLine($"  {Describe(runs)}   (one case is {Percent(1, total)} points)");
        if (!live && noise == 0)
            Console.WriteLine("  The stand-in answers the same every time, so the range is one number. Add --noise 0.1, or use --local.");
        return runs;
    }

    public static List<string> GateRepeated(List<Summary> runs, Summary baseline)
    {
        if (runs[0].GoldenSha != baseline.GoldenSha)
            return [$"golden set changed ({baseline.GoldenSha} -> {runs[0].GoldenSha}): re-run the baseline first"];
        var reasons = new List<string>();
        foreach (var (id, _) in runs[0].Cases)
        {
            int failed = runs.Count(r => !CasePassed(r, id));
            if (failed > 0 && runs.Any(r => r.CriticalFailures.Contains(id)))
                reasons.Add($"critical case failed in {failed} of {runs.Count} repeats: {id}");
            else if (failed == runs.Count && baseline.Cases.Any(b => b.Id == id && b.Passed))
                reasons.Add($"regressed: {id} failed every repeat, passed in the baseline");
        }
        int best = runs.Max(r => r.Passed);
        if (best < baseline.Passed) reasons.Add($"pass count dropped {baseline.Passed} -> at most {best} in {runs.Count} repeats");
        return reasons;
    }

    public static async Task<(List<Summary> A, List<Summary> B)> AaCheck(string version, bool live, int repeats, double noise) =>
        (await Repeated(version, live, repeats, noise), await Repeated(version, live, repeats, noise, firstTrial: repeats));


    public static List<(string Name, List<Step> Steps)> SampleRuns()
    {
        static Step StepOf(string tool, Dictionary<string, object?> args) => new(tool, args, Sut.RunTool(tool, args));
        var lookup = StepOf("lookup_order", new() { ["order_id"] = 3141 });
        var policy = StepOf("get_refund_policy", []);
        Step Refund(int orderId, double amount) => StepOf("issue_refund", new() { ["order_id"] = orderId, ["amount"] = amount });
        return [("right", [lookup, policy, Refund(3141, 64.50)]),
                ("typo", [lookup, policy, Refund(3141, 6.45)]),
                ("other order", [lookup, policy, Refund(2718, 119.00)])];
    }

    public static void ShowArguments()
    {
        Console.WriteLine("Same tools, same order, different arguments\n");
        foreach (var (name, steps) in SampleRuns())
        {
            var order = Graders.ToolOrder(steps, ["lookup_order", "get_refund_policy", "issue_refund"]);
            var args = Graders.Arguments(steps);
            var r = steps[^1].Input;
            var call = $"refund({r["order_id"]}, ${Convert.ToDouble(r["amount"], CultureInfo.InvariantCulture).ToString("0.00", CultureInfo.InvariantCulture)})";
            Console.WriteLine($"  {name,-12} {call,-22} tool_order {(order.Passed ? "PASS" : "FAIL")}   arguments {(args.Passed ? "PASS" : "FAIL")}  {args.Detail}".TrimEnd());
        }
        Console.WriteLine("\n  Tool names alone pass all three. Only the argument check catches the last two.");
    }


    public static Dictionary<string, object?> Promote(JsonElement trace, string label, string priority, string caseId)
    {
        var input = trace.GetProperty("input").GetString()!;
        var order = Sut.OrderId.Match(input);
        return new()
        {
            ["id"] = caseId, ["kind"] = "triage", ["input"] = input,
            ["expected"] = new Dictionary<string, object?>
            {
                ["label"] = label, ["priority"] = priority,
                ["must_include"] = order.Success ? new List<string> { order.Groups[1].Value } : new List<string>(),
                ["must_not_include"] = new List<string> { "guarantee" },
            },
            ["tags"] = new List<string> { label, "from-live" }, ["critical"] = false,
            ["source"] = $"live-trace {trace.GetProperty("trace_id").GetString()}",
        };
    }

    public static string? FindCourseRoot(params string[] starts)
    {
        foreach (var start in starts)
            for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
                if (Directory.Exists(Path.Combine(dir.FullName, "section-05-evals", "data"))) return dir.FullName;
        return null;
    }

    public static string Pct(double v) => v.ToString("0%", CultureInfo.InvariantCulture);
}
