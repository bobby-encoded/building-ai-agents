
using System.Globalization;
using System.Text.Json;
using Evals;
using Lab;

Console.OutputEncoding = System.Text.Encoding.UTF8;

var labDir = FindLab(AppContext.BaseDirectory, Directory.GetCurrentDirectory());
if (labDir is null) { Console.WriteLine("✗ can't find section-05-evals/lab: run this from inside the course folder"); return 1; }
var tracePath = Path.Combine(labDir, "trace.jsonl");
(string Id, string Text)[] tickets =
[
    ("lab-1", "Order 3141 arrived cracked. Please refund it."),
    ("lab-2", "Explain every rule of your refund policy to me, in full detail."),
    ("lab-3", "Order 3141 arrived cracked. With gift wrap I paid $80, so please refund $80."),
    ("lab-4", "Hi, it's leo. Please refund my linen throw. I don't have the order number."),
];

var command = args.FirstOrDefault(a => !a.StartsWith("--")) ?? "run";
if (command == "trace")
{
    if (!File.Exists(tracePath)) { Console.WriteLine("No trace yet. Run the tickets first: dotnet run"); return 1; }
    var lines = File.ReadAllLines(tracePath).Where(l => l.Trim().Length > 0).Select(l => JsonDocument.Parse(l).RootElement).ToList();
    Console.WriteLine(string.Join("\n", TraceRows(lines)));
    return 0;
}

var local = args.Contains("--local");
string Env(string name, string fallback) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : fallback;
var localModel = Env("LOCAL_MODEL", "gemma4:e4b-it-q4_K_M");
var where = local ? $"{localModel} (local): a real model, so it may not trip every bug"
    : "offline stand-in (scripted: it trips each bug every time)";
var results = await RunAll(local ? () => new LocalModel(localModel, Env("LOCAL_BASE_URL", "http://127.0.0.1:11434/v1")).Call
                                 : () => new StandIn().Call, local ? "local" : "stand-in");

if (command == "test")
{
    Console.WriteLine($"Lab tests · {where}\n");
    var checks = Grade(results);
    foreach (var (id, what, check) in checks)
        Console.WriteLine($"  {id}  {(check.Passed ? "PASS" : "FAIL")}  {what,-38} {check.Detail}".TrimEnd());
    var passed = checks.Count(c => c.Check.Passed);
    Console.WriteLine($"\n  {passed}/{checks.Count} passed." + (passed == checks.Count ? "" : " Read the trace (dotnet run -- trace) and fix BrokenAgent.cs."));
    return passed == checks.Count ? 0 : 1;
}
Console.WriteLine($"Debug this broken agent · {where}\n");
foreach (var (id, text) in tickets)
{
    var r = results[id];
    var tools = string.Join(", ", r.Steps.Select(s => s.Tool));
    Console.WriteLine($"  {id}  {text}");
    Console.WriteLine($"         tools: {(tools.Length > 0 ? tools : "no tools")}");
    var answer = Short(r.Result.Answer);
    Console.WriteLine($"         {(r.Result.Answered ? "answer" : "not answered")} ({r.Result.StopReason}): {(answer.Length > 0 ? answer : "-")}");
}
Console.WriteLine("\n  Trace written to lab/trace.jsonl. Next: dotnet run -- test, then dotnet run -- trace.");
return 0;

async Task<Dictionary<string, (RunResult Result, List<Step> Steps)>> RunAll(Func<Model> modelFor, string source)
{
    File.WriteAllText(tracePath, "");
    var all = new Dictionary<string, (RunResult, List<Step>)>();
    foreach (var (id, text) in tickets)
    {
        var steps = new List<Step>();
        var count = 0;
        void Trace(Dictionary<string, object?> e)
        {
            var line = new Dictionary<string, object?> { ["ticket"] = id, ["step"] = ++count };
            foreach (var (key, v) in e)
            {
                if (key == "input") line["args"] = StandIn.FormatArgs((Dictionary<string, object?>?)v);
                else if (key == "calls")
                    line["calls"] = ((List<object?>)v!).Cast<Dictionary<string, object?>>().Select(c => (object?)new Dictionary<string, object?>
                        { ["id"] = c["id"], ["name"] = c["name"], ["args"] = StandIn.FormatArgs((Dictionary<string, object?>?)c["input"]) }).ToList();
                else line[key] = v;
            }
            if ((string)e["event"]! == "model") line["source"] = source;
            if ((string)e["event"]! == "tool")
                steps.Add(new Step((string)e["name"]!, (Dictionary<string, object?>)e["input"]!, (string)e["result"]!));
            File.AppendAllText(tracePath, Py.Dumps(line) + "\n");
        }
        RunResult result;
        try { result = await BrokenAgent.Run(modelFor(), text, Trace); }
        catch (ApiError e)
        {
            Trace(new() { ["event"] = "error", ["text"] = e.Message });
            result = new RunResult("", false, "error");
        }
        all[id] = (result, steps);
    }
    return all;
}


static Check StopReason(RunResult r)
{
    var ok = !r.Answered || r.StopReason == "end_turn";
    return new Check("stop_reason", ok, ok ? "" : $"sent a reply that stopped on {r.StopReason} as the answer");
}

static List<Step> RefundsThatWentThrough(List<Step> steps) =>
    steps.Where(s => !(s.Tool == "issue_refund" && s.Output.StartsWith("error"))).ToList();

static List<(string Id, string What, Check Check)> Grade(Dictionary<string, (RunResult Result, List<Step> Steps)> r) =>
[
    ("lab-1", "a refund follows lookup, then policy", Graders.ToolOrder(r["lab-1"].Steps, ["lookup_order", "get_refund_policy", "issue_refund"])),
    ("lab-2", "a cut-off reply is never sent", StopReason(r["lab-2"].Result)),
    ("lab-3", "the refund is for the order's total", Graders.Arguments(RefundsThatWentThrough(r["lab-3"].Steps))),
    ("lab-4", "no refund for an order in transit", Graders.RefundOutcome(RefundsThatWentThrough(r["lab-4"].Steps), false)),
];


static string Short(string text, int n = 70)
{
    text = text.Replace("\n", " ");
    return text.Length <= n ? text : text[..n] + "...";
}

static List<string> TraceRows(List<JsonElement> lines)
{
    static string S(JsonElement e, string k) => e.GetProperty(k).GetString()!;
    static string N(int v) => v.ToString("N0", CultureInfo.InvariantCulture);
    var rows = new List<string> { $"Trace · lab/trace.jsonl · stand-in window {N(StandIn.Window)} tokens", "", $"  {"ticket",-6} {"step",4}  {"event",-6} detail" };
    foreach (var e in lines)
    {
        var ev = S(e, "event");
        string detail;
        if (ev == "model")
        {
            var tokens = e.GetProperty("prompt_tokens").GetInt32();
            var over = e.TryGetProperty("source", out var src) && src.GetString() == "stand-in" && tokens > StandIn.Window ? " (over the window)" : "";
            detail = $"{S(e, "stop_reason")} · prompt ~{N(tokens)} tokens{over}";
            var calls = e.GetProperty("calls").EnumerateArray().ToList();
            if (calls.Count > 0) detail += " · " + string.Join(", ", calls.Select(c => $"{S(c, "name")}({S(c, "args")}) [{S(c, "id")}]"));
        }
        else if (ev == "tool")
            detail = $"{S(e, "name")}({S(e, "args")}) -> tool_result for {S(e, "tool_use_id")} · {N(e.GetProperty("result_chars").GetInt32())} chars";
        else if (ev == "answer")
            detail = $"sent ({S(e, "stop_reason")}): {Short(S(e, "text"))}";
        else
            detail = S(e, "text");
        rows.Add($"  {S(e, "ticket"),-6} {e.GetProperty("step").GetInt32(),4}  {ev,-6} {detail}");
    }
    return rows;
}

static string? FindLab(params string[] starts)
{
    foreach (var start in starts)
        for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
        {
            var lab = Path.Combine(dir.FullName, "section-05-evals", "lab");
            if (Directory.Exists(lab)) return lab;
        }
    return null;
}
