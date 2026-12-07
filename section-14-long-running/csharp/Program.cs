
using AgentHarness;

Console.OutputEncoding = System.Text.Encoding.UTF8;

Environment.SetEnvironmentVariable("DESK_SECRET", Cases.Secret);
if (args.Contains("--test")) return Tests.RunAll();
const int PerDay = 12;
int? crashAt = args.Contains("--crash-at") ? int.Parse(args[Array.IndexOf(args, "--crash-at") + 1]) : null;
if (args.FirstOrDefault() == "backlog" && (args.Contains("--local") || crashAt is not null)) return BacklogKept(args.Contains("--local"), crashAt);
switch (args.FirstOrDefault())
{
    case "saleday":
        if (args.Contains("--local")) SaleDay.LocalRun();
        else foreach (var line in SaleDay.Report()) Console.WriteLine(line);
        break;
    case "plan":
        Console.WriteLine("Plan, run, replan: the weekly damaged-goods report for the supplier\n");
        foreach (var (title, replanning, down) in new[] {
            ("fixed plan, payments API down", false, new HashSet<string> { "payments_api" }),
            ("replanning, payments API down", true, new HashSet<string> { "payments_api" }),
            ("replanning, and the report store is down too", true, new HashSet<string> { "payments_api", "save_report" }) })
        {
            Console.WriteLine($"== {title}");
            foreach (var line in Planner.Run(replanning, down).Lines) Console.WriteLine($"  {line}");
            Console.WriteLine();
        }
        break;
    case "backlog":
        Console.WriteLine($"{LongRun.Backlog.Length} tickets, a {LongRun.ContextBudget}-token working context, {PerDay} tickets a day\n");
        var folder = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var job = new Job(folder);
            job.Start(LongRun.Backlog);
            int done = 0, compactions = 0, skipped = 0;
            foreach (var n in new[] { 1, 2 })
            {
                var left = job.Todo().Count(t => !t.Done);
                Console.WriteLine($"== day {n}: {(n == 1 ? "a fresh start" : "a new process reads todo.md and notes.md")}, {left} to do");
                var day = LongRun.WorkDay(new Job(folder), PerDay, line => Console.WriteLine($"  {line}"));
                (done, compactions, skipped) = (done + day.Done, compactions + day.Compactions, skipped + day.SkippedRefunds);
                Console.WriteLine($"  end of day: {day.Done} done, {job.Todo().Count(t => !t.Done)} left\n");
            }
            Console.WriteLine($"== {done} tickets over 2 days, {compactions} compactions, {skipped} repeat refund requests caught by notes.md");
            Console.WriteLine("  notes.md");
            foreach (var line in job.Notes()) Console.WriteLine($"    {line}");
        }
        finally { Directory.Delete(folder, recursive: true); }
        break;
    default:
        Console.WriteLine("Section 14 · dotnet run -- plan | backlog | saleday | --test");
        break;
}
return 0;

static int BacklogKept(bool local, int? crashAt)
{
    const string folder = "backlog-job";
    Directory.CreateDirectory(folder);
    var job = new Job(folder);
    if (!File.Exists(Path.Combine(folder, "todo.md")) || job.Todo().All(t => t.Done))
    {
        job.Start(LongRun.Backlog);
        Console.WriteLine($"== a fresh start in {folder}/: {LongRun.Backlog.Length} to do");
    }
    else Console.WriteLine($"== resuming: a new process reads {folder}/todo.md and notes.md, {job.Todo().Count(t => !t.Done)} to do");
    Func<string, string, (string, List<int>)>? handle = null;
    if (local)
    {
        if (RealModel.Available() is { Length: > 0 } problem) { Console.WriteLine(problem); return 0; }
        Console.WriteLine($"   each ticket on {RealModel.Model} through section 12's harness (local, real model output; yours will differ)");
        handle = (customer, text) =>
        {
            var o = Loops.Harness(text, [], new RealModel(), customer);
            return (string.Join(" ", o.Answer.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), o.Pending);
        };
    }
    Day day;
    try { day = LongRun.WorkDay(job, LongRun.Backlog.Length, line => Console.WriteLine($"  {line}"), handle, crashAt); }
    catch (Crash stop) { Console.WriteLine($"  {stop.Message}: run the same command again to resume"); return 1; }
    Console.WriteLine($"== {day.Done} tickets this run, {day.Compactions} compactions, {day.SkippedRefunds} repeat refund requests caught by notes.md");
    Console.WriteLine($"  {folder}/notes.md");
    foreach (var line in job.Notes()) Console.WriteLine($"    {line}");
    return 0;
}
