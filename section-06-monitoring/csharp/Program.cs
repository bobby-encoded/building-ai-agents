
using AgentLoop;
using Monitoring;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

Console.OutputEncoding = System.Text.Encoding.UTF8;
LoadDotEnv(FindRepoRoot() is { } root ? Path.Combine(root, ".env") : null);
if (args.Contains("--test")) return MonitoringTests.RunAll();

var command = args.FirstOrDefault(a => !a.StartsWith("--")) ?? "trace";
switch (command)
{
    case "trace":
        await TraceDemo();
        break;
    case "report":
        var tickets = new List<Ticket>();
        for (var i = 0; i < Release.Customers.Length; i++)
            tickets.Add(await Desk.RunTicket(new AgentVersion("v2"), Release.Traffic[i % Release.Traffic.Length], Release.Customers[i], "v2"));
        Console.WriteLine("Daily report (cost and time are estimates on the offline stand-in)\n");
        Console.WriteLine(string.Join("\n", Report.Lines(tickets)));
        break;
    case "release":
        foreach (var (live, candidate) in new[] { ("v1", "v2"), ("v2", "v3") })
        {
            var failed = await Release.Gate(candidate);
            Console.WriteLine($"{candidate} replaces {live}?");
            Console.WriteLine($"  gate     {Release.Golden.Length - failed.Count} of {Release.Golden.Length} golden cases pass"
                + (failed.Count > 0 ? $" (fails: {string.Join(", ", failed)})" : ""));
            if (failed.Count > 0)
            {
                Console.WriteLine("  → stop: fix it before it meets a customer\n");
                continue;
            }
            var (differ, total, dropped) = await Release.Shadow(live, candidate);
            Console.WriteLine($"  shadow   {differ} of {total} answers differ; {dropped.Count} refund{(dropped.Count == 1 ? "" : "s")} dropped (a dry run)");
            var (b, test, why) = await Release.Canary(live, candidate);
            Console.WriteLine($"  canary   {test.Tickets} of {Release.Customers.Length} customers on {candidate}: "
                + $"handed to a person {b.Handed}/{b.Tickets} → {test.Handed}/{test.Tickets}; "
                + $"calls per ticket {b.PerTicket()} → {test.PerTicket()}");
            Console.WriteLine(why.Length > 0 ? $"  → roll back to {live}: {why}\n" : $"  → promote {candidate}\n");
        }
        break;
    case "ab":
        Console.WriteLine("A/B test, v1 against v2, 200 customers\n");
        Console.WriteLine(string.Join("\n", await Release.Ab("v1", "v2")));
        break;
    default:
        Console.WriteLine("Commands: trace [--bug] [--otlp] [--local|--live], report, release, ab, --test");
        break;
}
return 0;

async Task TraceDemo()
{
    using var collect = new Collect();
    TracerProvider? otlp = null;
    if (args.Contains("--otlp"))
    {
        var endpoint = (Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT") is { Length: > 0 } e ? e : "http://localhost:4318").TrimEnd('/') + "/v1/traces";
        otlp = Sdk.CreateTracerProviderBuilder()
            .SetResourceBuilder(ResourceBuilder.CreateEmpty().AddService("desk-cs"))
            .AddSource(Desk.SourceName)
            .AddOtlpExporter(o => { o.Endpoint = new Uri(endpoint); o.Protocol = OtlpExportProtocol.HttpProtobuf; })
            .Build();
    }
    var tools = args.Contains("--bug") ? Desk.WithCachedLookup(Shop.Tools) : (IReadOnlyList<AgentTool>)Shop.Tools;
    IChatModel model = args.Contains("--local") ? new LocalModel() : args.Contains("--live") ? new ClaudeModel() : new AgentVersion("v2");
    foreach (var (customer, ask) in new[] { ("maya", "Order 3141 arrived cracked, can I get a refund?"), ("leo", "Where is order 2718?") })
    {
        collect.Spans.Clear();
        var done = await Desk.RunTicket(model, ask, customer, "v2", tools);
        Console.WriteLine($"{customer}: {ask}\n");
        Console.WriteLine(string.Join("\n", Traces.Tree(collect.Spans)));
        Console.WriteLine($"\n  reply: {done.Answer}\n");
    }
    if (otlp is not null)
    {
        otlp.Dispose();
        Console.WriteLine("Sent to the trace viewer (open the Aspire dashboard's Traces page).");
    }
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
