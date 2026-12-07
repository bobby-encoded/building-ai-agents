
using AgentLoop;

Console.OutputEncoding = System.Text.Encoding.UTF8;

const string DefaultAsk = "Order 3141 arrived cracked. I'd like a refund please.";
const string StandIn = "scripted stand-in (offline, not a real model)";
string[] flagNames = ["--live", "--local", "--compare", "--tools", "--cache"];

LoadDotEnv(FindRepoRoot() is { } root ? Path.Combine(root, ".env") : null);

if (args.Contains("--test")) return Tests.RunAll();

var flags = args.Where(flagNames.Contains).ToHashSet();
var words = args.Where(a => !flagNames.Contains(a)).ToArray();
var ask = words.Length > 0 ? string.Join(" ", words) : DefaultAsk;

if (flags.Contains("--tools")) { ToolDesign.Show(); return 0; }
if (flags.Contains("--cache")) { await Caching(); return 0; }
if (flags.Contains("--compare")) return await Compare(ask);
if (flags.Contains("--live"))
{
    if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY")))
    {
        Console.WriteLine("✗ --live needs ANTHROPIC_API_KEY (put it in .env at the repo root)");
        return 1;
    }
    await Ticket(new ClaudeModel(), "Claude (live)", ask);
}
else if (flags.Contains("--local"))
{
    if (NeedLocal() is { } problem) return problem;
    await Ticket(new LocalModel(), $"{LocalModel.Model} (local, real; varies from run to run)", ask);
}
else await Ticket(new ScriptedModel(), StandIn, ask);
return 0;

static string CostLine(IChatModel model)
{
    string Tokens(int calls, Usage u) => $"{ToolDesign.Plural(calls, "model call")}, {u.Prompt:N0} tokens in, {u.OutputTokens:N0} out";
    return model switch
    {
        ScriptedModel s => $"{Tokens(s.Calls, s.Usage)}, about ${Cost.Usd(s.Usage):F4} at Sonnet 5.5 prices (estimated: the stand-in counts characters)",
        LocalModel l => $"{Tokens(l.Calls, l.Usage)}. $0 on your machine; about ${Cost.Usd(l.Usage):F4} at Sonnet 5.5 prices",
        ClaudeModel c => $"{Tokens(c.Calls, c.Usage)} ({c.Usage.CacheRead:N0} read from cache), ${Cost.Usd(c.Usage, c.Model):F4} at {c.Model} prices",
        _ => "",
    };
}

static async Task<string> Ticket(IChatModel model, string label, string ask, Action<string>? log = null)
{
    Shop.AuditLog.Clear();
    Console.WriteLine($"Customer: {ask}");
    Console.WriteLine($"Model:    {label}\n");
    var answer = await Loop.Run(model, ask, Shop.Tools, (name, args) => Approval.Approve(name, args), log: log);
    Console.WriteLine($"\nAgent:    {answer}");
    Console.WriteLine($"Audit:    {(Shop.AuditLog.Count > 0 ? "['" + string.Join("', '", Shop.AuditLog) + "']" : "no irreversible actions")}");
    Console.WriteLine($"Cost:     {CostLine(model)}");
    return answer;
}

static int? NeedLocal()
{
    var problem = LocalModel.Available();
    if (problem == "") return null;
    Console.WriteLine($"✗ {problem}");
    return 1;
}

static async Task<int> Compare(string ask)
{
    if (NeedLocal() is { } problem) return problem;
    var rows = new List<string[]>();
    foreach (var (model, label) in new (IChatModel, string)[] { (new ScriptedModel(), StandIn), (new LocalModel(), $"{LocalModel.Model} (local, real)") })
    {
        var calls = new List<string>();
        void Log(string line)
        {
            Console.WriteLine(line);
            if (line.StartsWith("→ tool_use")) calls.Add(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[2]);
        }
        var answer = await Ticket(model, label, ask, Log);
        var (n, u) = model switch { ScriptedModel s => (s.Calls, s.Usage), LocalModel l => (l.Calls, l.Usage), _ => (0, new Usage()) };
        rows.Add([label.Split(" (")[0], calls.Count > 0 ? string.Join(" → ", calls) : "none",
            Shop.AuditLog.Count > 0 ? string.Join(", ", Shop.AuditLog) : "none", $"{n} calls, {u.Prompt:N0} in / {u.OutputTokens:N0} out", answer]);
        Console.WriteLine("\n" + new string('-', 60) + "\n");
    }
    Console.WriteLine("Side by side (the local model's run varies from run to run):\n");
    string[] names = ["model", "tools", "refunds", "tokens", "answer"];
    for (var i = 0; i < names.Length; i++)
        Console.WriteLine($"  {names[i],-8}  " + string.Join("\n            ", rows.Select(r => r[i])));
    return 0;
}

static async Task Caching()
{
    var model = new ScriptedModel();
    Shop.AuditLog.Clear();
    await Loop.Run(model, DefaultAsk, Shop.Tools, (_, _) => true, log: _ => { });
    Console.WriteLine("The refund ticket, call by call, at Sonnet 5.5 prices (token counts estimated from the stand-in)\n");
    Console.WriteLine("Our prompt as it is: system prompt, three tools, the conversation so far");
    Cost.CachingTable(model.PerCall);
    Console.WriteLine($"  Under {Cost.MinCacheable} tokens nothing caches, so caching changes nothing here.\n");
    Console.WriteLine($"The same ticket with a {Cost.HandbookTokens:N0}-token support handbook in the system prompt");
    var (before, after) = Cost.CachingTable(Cost.PlusHandbook(model.PerCall));
    Console.WriteLine($"  Caching saves {Math.Round((1 - after / before) * 100, MidpointRounding.ToEven)}% of this ticket. Each call re-reads the last one's prompt at "
        + "a twentieth of the price.");
    Console.WriteLine($"  At 400 tickets a week: ${before * 400:F2} without caching, ${after * 400:F2} with it.");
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
