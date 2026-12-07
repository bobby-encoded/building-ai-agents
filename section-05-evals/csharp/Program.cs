
using System.Globalization;
using System.Text.Json;
using Evals;

Console.OutputEncoding = System.Text.Encoding.UTF8;

var root = Harness.FindCourseRoot(AppContext.BaseDirectory, Directory.GetCurrentDirectory());
if (root is null)
{
    Console.WriteLine("✗ can't find section-05-evals/data: run this from inside the course folder");
    return 1;
}
LoadDotEnv(Path.Combine(root, ".env"));
Harness.Data = Path.Combine(root, "section-05-evals", "data");
if (args.Contains("--test")) return await Tests.RunAll();

var live = args.Contains("--live") || args.Contains("--local");
if (args.Contains("--local"))
{
    Sut.ModelSource = "local";
    var problem = Sut.LocalAvailable();
    if (problem != "") { Console.WriteLine($"✗ --local: {problem}"); return 1; }
}
else if (live && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY")))
{
    Console.WriteLine("✗ --live needs ANTHROPIC_API_KEY (put it in .env at the repo root), or use --local for a local model");
    return 1;
}
string Opt(string name, string fallback) => Array.IndexOf(args, name) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
var command = args.Length > 0 && !args[0].StartsWith("--") ? args[0] : "run";
var version = Opt("--sut", "v1");
var repeats = int.Parse(Opt("--repeat", "1"), CultureInfo.InvariantCulture);
var noise = double.Parse(Opt("--noise", "0"), CultureInfo.InvariantCulture);
if (command is "run" or "gate" && repeats > 1) command += "-repeated";

switch (command)
{
    case "run-repeated":
        await Harness.ShowRepeated(version, live, repeats, noise);
        break;
    case "gate-repeated":
    {
        var reasons = Harness.GateRepeated(await Harness.ShowRepeated(version, live, repeats, noise),
            Harness.FromJson(File.ReadAllText(Path.Combine(Harness.Data, "baseline.json"))));
        Console.WriteLine($"\nGATE: {(reasons.Count > 0 ? "BLOCK" : "PASS")}");
        foreach (var reason in reasons) Console.WriteLine($"  - {reason}");
        return reasons.Count > 0 ? 1 : 0;
    }
    case "aa":
    {
        var (a, b) = await Harness.AaCheck(version, live, Math.Max(repeats, 2), noise);
        var where = live ? Sut.ModelSourceName() : $"offline stand-in, {Harness.Pct(noise)} simulated label noise";
        Console.WriteLine($"A/A check · sut {version} twice, nothing changed · {where} · {a.Count} repeats each\n");
        Console.WriteLine($"  A1  {Harness.Describe(a)}");
        Console.WriteLine($"  A2  {Harness.Describe(b)}");
        var gap = Math.Abs(Harness.Percent(a.Sum(r => r.Passed), a[0].Total * a.Count) - Harness.Percent(b.Sum(r => r.Passed), b[0].Total * b.Count));
        Console.WriteLine($"\n  The same config scored {gap} points apart. A change has to beat that gap, and its interval has to"
            + "\n  clear the baseline's, before you believe it.");
        break;
    }
    case "run":
    {
        var summary = await Harness.Run(version, live);
        if (args.Contains("--save-baseline"))
        {
            File.WriteAllText(Path.Combine(Harness.Data, "baseline.json"), Harness.ToJson(summary));
            Console.WriteLine("  saved data/baseline.json");
        }
        break;
    }
    case "gate":
    {
        var reasons = Harness.Gate(await Harness.Run(version, live),
            Harness.FromJson(File.ReadAllText(Path.Combine(Harness.Data, "baseline.json"))));
        Console.WriteLine($"\nGATE: {(reasons.Count > 0 ? "BLOCK" : "PASS")}");
        foreach (var reason in reasons) Console.WriteLine($"  - {reason}");
        return reasons.Count > 0 ? 1 : 0;
    }
    case "calibrate":
    {
        var labels = Harness.ReadJsonl("human_labels.jsonl");
        var judgeName = !live ? "offline stand-in (rules, not a model)"
            : Sut.ModelSource == "local" ? $"{Sut.LocalJudgeModel} (local)" : "Claude (live)";
        Console.WriteLine($"Judge: {judgeName}\n");
        var human = new List<bool>();
        var model = new List<bool>();
        foreach (var x in labels)
        {
            var v = await Judge.Run(x.GetProperty("ticket").GetString()!, x.GetProperty("reply").GetString()!, live);
            var h = x.GetProperty("human_pass").GetBoolean();
            human.Add(h);
            model.Add(v.Passed);
            var agree = v.Passed == h ? "agree" : "DISAGREE";
            Console.WriteLine($"  {x.GetProperty("id").GetString()}  human {(h ? "pass" : "fail"),-5} judge {(v.Passed ? "pass" : "fail"),-5} {agree,-9} {v.Reason}");
        }
        var agreement = (double)human.Zip(model).Count(p => p.First == p.Second) / human.Count;
        Console.WriteLine($"\n  agreement {Harness.Pct(agreement)}, Cohen's kappa {Judge.CohenKappa(human, model).ToString("0.00", CultureInfo.InvariantCulture)}   "
            + "(rule of thumb: trust a judge above 0.6, and keep checking)");
        break;
    }
    case "passk":
    {
        int k = int.Parse(Opt("--k", "5"), CultureInfo.InvariantCulture);
        noise = double.Parse(Opt("--noise", "0.25"), CultureInfo.InvariantCulture);
        var sampling = Sut.ModelSource == "local" ? ", temperature 1" : "";
        Console.WriteLine($"pass@k vs pass^k · k={k} · " + (live ? $"{Sut.ModelSourceName()}{sampling}: real variability, it changes from run to run\n"
            : $"simulated variability: {Harness.Pct(noise)} of trials pick a wrong label\n"));
        var rows = await Harness.PassK(k, noise, live);
        foreach (var (id, trials) in rows)
            Console.WriteLine($"  {id}  {string.Concat(trials.Select(t => t ? "✓" : "✗"))}   pass@{k} {(trials.Any(t => t) ? "yes" : "no "),-3}  "
                + $"pass^{k} {(trials.All(t => t) ? "yes" : "no")}");
        Console.WriteLine($"\n  pass@{k} (worked at least once: capability)  {rows.Count(r => r.Trials.Any(t => t))}/{rows.Count}");
        Console.WriteLine($"  pass^{k} (worked every time: reliability)    {rows.Count(r => r.Trials.All(t => t))}/{rows.Count}");
        break;
    }
    case "args":
        Harness.ShowArguments();
        break;
    case "analyse":
        return await Analysis.Command(args[1..]);
    case "promote":
    {
        var trace = Harness.ReadJsonl("traces.jsonl").First(t => t.GetProperty("trace_id").GetString() == args[1]);
        var caseObj = Harness.Promote(trace, Opt("--label", "refund"), Opt("--priority", "normal"), Opt("--id", "tri-010"));
        Console.WriteLine($"Trace {args[1]} ({trace.GetProperty("feedback").GetString()}): {trace.GetProperty("note").GetString()}\n");
        Console.WriteLine("New golden case (append to data/golden.jsonl):");
        var line = Py.Dumps(caseObj);
        Console.WriteLine("  " + line);
        var checks = await Harness.Grade(JsonDocument.Parse(line).RootElement, version, live);
        var failed = string.Join("; ", checks.Where(c => !c.Passed).Select(c => $"{c.Name}: {c.Detail}"));
        Console.WriteLine($"\nAgainst sut {version}: {(failed.Length == 0 ? "PASS" : "FAIL  " + failed)}");
        if (failed.Length > 0) Console.WriteLine("It fails until the bug is fixed. That's the point: it stays in the set as a regression test.");
        break;
    }
    default:
        throw new ArgumentException($"unknown command '{command}'");
}
return 0;

static void LoadDotEnv(string? path)
{
    if (path is null || !File.Exists(path)) return;
    foreach (var raw in File.ReadAllLines(path))
    {
        var line = raw.Trim();
        var eq = line.IndexOf('=');
        if (eq <= 0 || line.StartsWith('#')) continue;
        var (key, value) = (line[..eq], line[(eq + 1)..]);
        if (value.Length > 0 && Environment.GetEnvironmentVariable(key) is null)
            Environment.SetEnvironmentVariable(key, value);
    }
}
