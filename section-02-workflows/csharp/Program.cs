
using WorkflowPatterns;

Console.OutputEncoding = System.Text.Encoding.UTF8;

LoadDotEnv(FindRepoRoot() is { } root ? Path.Combine(root, ".env") : null);
if (args.Contains("--test")) return await Tests.RunAll();

var live = args.Contains("--live");
if (live && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY")))
{
    Console.WriteLine("✗ --live needs ANTHROPIC_API_KEY (put it in .env at the repo root)");
    return 1;
}
string[] names = args.Where(a => a != "--live").ToArray() is { Length: > 0 } picked
    ? picked : ["chain", "route", "parallel", "orchestrate", "evaluate"];
ILlm llm = live ? new ClaudeLlm() : new OfflineLlm();
Console.WriteLine($"Model: {(live ? "Claude (live)" : "offline stand-in (rules, not a real model)")}\n");
foreach (var name in names) await Run(name, llm);
return 0;

static void Log(string label, string text)
{
    var lines = text.Split('\n');
    Console.WriteLine($"  {label,-10} {lines[0]}");
    foreach (var line in lines.Skip(1)) Console.WriteLine($"  {"",-10} {line}");
}

static void Ticket(string label, string text) => Console.WriteLine($"  {label,-10} {text}");

static async Task Run(string name, ILlm llm)
{
    var start = llm.Calls.Count;
    switch (name)
    {
        case "chain":
            Console.WriteLine("== 2.1 Prompt chaining: extract -> gate -> draft -> gate");
            foreach (var ticket in new[] { Desk.Damaged, Desk.NoOrder })
            {
                Ticket("ticket", ticket);
                Log("answer", await Patterns.Chain(llm, ticket, Log));
            }
            break;
        case "route":
            Console.WriteLine("== 2.2 Routing: classify on the fast model, answer on the right tier");
            foreach (var ticket in Desk.Tickets)
            {
                Ticket("ticket", ticket);
                await Patterns.Route(llm, ticket, Log);
            }
            break;
        case "parallel":
            Console.WriteLine("== 2.3a Parallelization, sectioning: guardrail and answer at the same time");
            foreach (var ticket in new[] { Desk.Tickets[2], Desk.CardInTicket })
            {
                Ticket("ticket", ticket);
                await Patterns.Sectioning(llm, ticket, Log);
            }
            Console.WriteLine("== 2.3b Parallelization, voting: three votes, majority wins");
            Ticket("ticket", Desk.Outage);
            await Patterns.Vote(llm, Desk.Outage, Log);
            break;
        case "orchestrate":
            Console.WriteLine("== 2.4 Orchestrator-workers: the model plans, code runs the workers in parallel");
            Ticket("request", Desk.ReleaseRequest);
            await Patterns.Orchestrate(llm, Desk.ReleaseRequest, Log);
            break;
        case "evaluate":
            Console.WriteLine("== 2.5 Evaluator-optimizer: writer and judge, at most 3 rounds");
            Ticket("ticket", Desk.RefundComplaint);
            await Patterns.EvaluateOptimize(llm, Desk.RefundComplaint, Log);
            break;
        case "maf":
            await Maf.Run(llm);
            break;
        default:
            throw new ArgumentException($"unknown pattern '{name}'");
    }
    var calls = llm.Calls.Skip(start).ToList();
    var fast = calls.Count(c => c.Tier == Tier.Fast);
    Console.WriteLine($"  {"cost",-10} {calls.Count} model calls ({fast} fast, {calls.Count - fast} smart)\n");
}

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

static string? FindRepoRoot()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null && !File.Exists(Path.Combine(dir.FullName, ".env.example"))) dir = dir.Parent;
    return dir?.FullName;
}
