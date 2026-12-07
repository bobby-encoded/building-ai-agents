
using AgentHarness;

Console.OutputEncoding = System.Text.Encoding.UTF8;

Environment.SetEnvironmentVariable("DESK_SECRET", Cases.Secret);
if (args.Contains("--test")) return Tests.RunAll();
const int W = 38;
switch (args.FirstOrDefault())
{
    case "sandbox": SandboxDemo(); break;
    case "policy": PolicyDemo(); break;
    case "context": ContextEngineering.Demo(); break;
    case "failures": Failures.Demo(); break;
    case "rot": return Rot.Run(args.Contains("--local"));
    case "steps": StepsDemo(); break;
    case "trace": TraceDemo(args.Contains("--planted"), args.Contains("--otlp")); break;
    case "live": return Live();
    default: Table(); break;
}
return 0;

static int[] Table(Func<IModel>? makeModel = null, string title = "")
{
    Console.WriteLine(title != "" ? title : "Same scripted model, three loops (offline: the stand-in is scripted to make each mistake)\n");
    var kinds = Cases.LoopKinds;
    Console.WriteLine($"  {"ticket",-28} {kinds[0].Label,-W} {kinds[1].Label,-W} {kinds[2].Label}");
    var totals = kinds.Select(_ => new int[3]).ToArray();
    foreach (var c in Cases.All)
    {
        var cells = new List<string>();
        for (var k = 0; k < kinds.Length; k++)
        {
            var (why, calls, used) = Cases.ScoreWith(kinds[k].Run, c, makeModel);
            totals[k][0] += why == "" ? 1 : 0;
            totals[k][1] += calls;
            totals[k][2] += used;
            cells.Add(why == "" ? "✓" : $"✗ {why}");
        }
        Console.WriteLine($"  {c.Name,-28} {cells[0],-W} {cells[1],-W} {cells[2]}");
    }
    var n = Cases.All.Length;
    Console.WriteLine();
    foreach (var (row, i) in new[] { ("passed", 0), ("model calls", 1), ("tokens sent", 2) })
    {
        var cells = totals.Select(t => i == 0 ? $"{t[0]}/{n}" : $"{t[i]}").ToArray();
        Console.WriteLine($"  {row,-28} {cells[0],-W} {cells[1],-W} {cells[2]}");
    }
    Console.WriteLine("\n  The model didn't change. The loop around it did.");
    return [.. totals.Select(t => t[0])];
}

static int Live()
{
    var problem = RealModel.Available();
    if (problem != "") { Console.WriteLine(problem); return 1; }
    var passed = Table(() => new RealModel(),
        $"Same real model, three loops: {RealModel.Model}, running locally (results vary from run to run)\n");
    var n = Cases.All.Length;
    int[] standIn = [.. Cases.LoopKinds.Select(k => Cases.All.Count(c => Cases.ScoreWith(k.Run, c).Why == ""))];
    Console.WriteLine($"\n  {"",-28} {"bare loop",-10} {"section 1",-10} harness");
    Console.WriteLine($"  {"scripted stand-in",-28} {$"{standIn[0]}/{n}",-10} {$"{standIn[1]}/{n}",-10} {standIn[2]}/{n}");
    Console.WriteLine($"  {RealModel.Model,-28} {$"{passed[0]}/{n}",-10} {$"{passed[1]}/{n}",-10} {passed[2]}/{n}");
    return 0;
}

static void SandboxDemo()
{
    Console.WriteLine("Code the agent runs: bare vs sandboxed (process limits only; production adds a container)\n");
    Console.WriteLine("== reads an environment variable");
    var code = "import os; print(os.environ.get('DESK_SECRET', 'no secret here'))";
    Console.WriteLine($"  bare       {Sandbox.RunBare(code)}");
    Console.WriteLine($"  sandboxed  {Sandbox.RunSandboxed(code)}");
    Console.WriteLine("== writes a file in the current folder");
    code = "open('agent-was-here.txt', 'w').write('x'); print('wrote agent-was-here.txt')";
    foreach (var (label, run) in new (string, Func<string, string>)[] { ("bare     ", Sandbox.RunBare), ("sandboxed", Sandbox.RunSandboxed) })
    {
        var output = run(code);
        var left = File.Exists("agent-was-here.txt");
        File.Delete("agent-was-here.txt");
        Console.WriteLine($"  {label}  {output}   (left in your folder: {(left ? "yes" : "no")})");
    }
    Console.WriteLine("== never finishes");
    Console.WriteLine("  bare       not run: with no time limit it would never return");
    Console.WriteLine($"  sandboxed  {Sandbox.RunSandboxed("while True: pass")}");
}

static void PolicyDemo()
{
    Console.WriteLine("One policy decides every call: allow, ask a person, or deny\n");
    foreach (var (customer, tool, arg) in new[] { ("maya", "lookup_order", "3141"), ("maya", "refund", "3141"),
                 ("leo", "refund", "3141"), ("leo", "refund", "1618"), ("maya", "run_python", "print(1 + 1)") })
    {
        var (decision, reason) = Loops.Policy(tool, arg, customer);
        Console.WriteLine($"  {customer,-5} {$"{tool}({arg})",-26} {decision,-6} {reason}");
    }
}

static void StepsDemo()
{
    Console.WriteLine("Inside the harness: every step is checked, decided and written down\n");
    foreach (var index in new[] { 1, 3, 2, 7, 8 })
    {
        var c = Cases.All[index];
        Console.WriteLine($"== {c.Name}: \"{c.Ticket}\"");
        var o = Loops.Harness(c.Ticket, c.Long ? Cases.History : [], new ScriptedModel(), c.Customer);
        foreach (var line in o.Trace) Console.WriteLine($"  {line}");
        Console.WriteLine();
    }
}

static void TraceDemo(bool planted, bool otlp)
{
    List<Span> spans = [];
    if (planted)
    {
        Console.WriteLine("A planted bug: state that leaks from one run into the next (offline)\n");
        var runs = Planted.RunAll(fixedVersion: false);
        for (var i = 0; i < runs.Count; i++)
        {
            Console.WriteLine($"== run {i + 1}, {Planted.Tickets[i].Customer}: \"{Planted.Tickets[i].Ticket}\"");
            Console.WriteLine($"  reply: {runs[i].Answer}");
        }
        Console.WriteLine();
        foreach (var o in runs) foreach (var line in Tracing.Tree(o.Span!)) Console.WriteLine($"  {line}");
        Console.WriteLine();
        var problems = Planted.Mismatches(runs);
        foreach (var problem in problems.Count > 0 ? problems : ["no mismatches"]) Console.WriteLine($"  check   {problem}");
        var fixedRuns = Planted.RunAll(fixedVersion: true);
        Console.WriteLine("\n== the fix: the cache lives inside one run, keyed by order number");
        Console.WriteLine($"  run 2 reply: {fixedRuns[1].Answer}");
        var left = Planted.Mismatches(fixedRuns);
        Console.WriteLine($"  check   {(left.Count > 0 ? string.Join("; ", left) : "every refund used the order that was looked up")}");
        spans.AddRange(runs.Select(o => o.Span!));
    }
    else
    {
        Console.WriteLine("One trace per run: invoke_agent, then a chat span per model call and an execute_tool span per tool call\n");
        foreach (var index in Cases.Traced)
        {
            var c = Cases.All[index];
            var o = Loops.Harness(c.Ticket, c.Long ? Cases.History : [], new ScriptedModel(), c.Customer);
            Console.WriteLine($"== {c.Name}: \"{c.Ticket}\"");
            foreach (var line in Tracing.Tree(o.Span!)) Console.WriteLine($"  {line}");
            Console.WriteLine();
            spans.Add(o.Span!);
        }
    }
    if (otlp) Console.WriteLine($"\n  {Otlp.Export(spans)}");
}
