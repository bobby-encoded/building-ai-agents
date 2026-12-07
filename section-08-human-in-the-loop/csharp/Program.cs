
using DurableAgents;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Agents.AI.Workflows.Checkpointing;

Console.OutputEncoding = System.Text.Encoding.UTF8;

string command = args.Length > 0 ? args[0] : "help";
string? runIdArg = args.Length > 1 && !args[1].StartsWith("--") ? args[1] : null;
Chaos.CrashInTool = Option("--crash-in");
Chaos.Flaky = args.Contains("--flaky");
Chaos.EmailDown = args.Contains("--email-down");
string ticket = Option("--ticket") ?? "Order 3141 arrived cracked. I want a refund.";

string checkpointDir = Path.Combine(Program.StateDir, "checkpoints");
if (command == "--test") Environment.Exit(await Tests.RunAll());
LoadDotEnv(Path.Combine(Program.SectionDir, "..", ".env"));

switch (command)
{
    case "run":
    {
        Model.IsLive = args.Contains("--live");
        if (Model.IsLive && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY")))
        {
            Console.WriteLine("✗ --live needs ANTHROPIC_API_KEY (put it in .env at the repo root)");
            Environment.Exit(1);
        }

        string runId = Option("--run-id") ?? "r-" + Convert.ToHexString(Guid.NewGuid().ToByteArray())[..6].ToLowerInvariant();
        Console.WriteLine($"run {runId} started ({(Model.IsLive ? "live Claude" : "offline scripted model")})");
        using var store = new FileSystemJsonCheckpointStore(new DirectoryInfo(checkpointDir));
        CheckpointManager manager = CheckpointManager.CreateJson(store);
        Desk.SetStatus(runId, "running", live: Model.IsLive);
        Desk.SaveTicket(runId, ticket);
        await using StreamingRun run = await InProcessExecution.RunStreamingAsync(
            RefundWorkflow.Build(runId), new TurnInput(ticket, null), manager, runId);
        await Drive(run, runId, decision: null);
        break;
    }
    case "resume":
    case "approve":
    case "reject":
    {
        string runId = runIdArg ?? throw new ArgumentException($"usage: dotnet run -- {command} RUN_ID");
        bool? decision = command == "resume" ? null : command == "approve";
        if (decision is bool d && Desk.RecordDecision(runId, d) is var (first, by))
        {
            Console.WriteLine($"{runId} was already {(first ? "approved" : "rejected")} by {by}: nothing changed");
            break;
        }

        await Resume(runId, decision, timedOut: false);
        break;
    }
    case "review":
    {
        string runId = runIdArg ?? throw new ArgumentException("usage: dotnet run -- review RUN_ID");
        if (Desk.Handoffs(runId) is { Count: > 0 } tasks)
        {
            foreach (string task in tasks)
                foreach (string line in Desk.RenderHandoff(runId, task)) Console.WriteLine(line);
            break;
        }

        if (Desk.GetStatus(runId) is not ("waiting", _))
        {
            Console.WriteLine($"{runId} isn't waiting for an approval");
            break;
        }

        await Resume(runId, decision: null, timedOut: false, review: true);
        break;
    }
    case "tick":
    {
        double days = double.Parse(Option("--pretend-days") ?? "0", System.Globalization.CultureInfo.InvariantCulture);
        DateTimeOffset now = DateTimeOffset.UtcNow.AddDays(days);
        var expired = Desk.Runs().Where(r => r.Status == "waiting" && Desk.DaysLeft(r.RunId, now) <= 0).ToList();
        Console.WriteLine($"tick (pretending {days:0.##} day{(days == 1 ? "" : "s")} passed): {expired.Count} expired timer(s)");
        foreach (var run in expired)
        {
            await Resume(run.RunId, decision: false, timedOut: true);
        }

        break;
    }
    case "status":
    {
        if (runIdArg is null)
        {
            Console.WriteLine("runs:");
            foreach (var (id, status, _) in Desk.Runs())
            {
                string waiting = status == "waiting" ? $"on approval, deadline in {Desk.DaysLeft(id, DateTimeOffset.UtcNow):F1} days" : "";
                Console.WriteLine($"  {id,-8} {status,-10} {waiting}".TrimEnd());
            }

            break;
        }

        using var store = new FileSystemJsonCheckpointStore(new DirectoryInfo(checkpointDir));
        Console.WriteLine($"checkpoints for {runIdArg}:");
        int n = 0;
        foreach (CheckpointInfo info in await store.RetrieveIndexAsync(runIdArg))
        {
            System.Text.Json.JsonElement snapshot = await store.RetrieveCheckpointAsync(runIdArg, info);
            Console.WriteLine($"  {++n,2} {info.CheckpointId[..8]}  {Describe(snapshot)}");
        }

        break;
    }
    case "ledger":
    {
        using var conn = Desk.Open();
        using var query = conn.CreateCommand();
        query.CommandText = "SELECT idempotency_key, action, detail FROM ledger ORDER BY created_at";
        using var reader = query.ExecuteReader();
        Console.WriteLine("side-effect ledger:");
        while (reader.Read())
        {
            Console.WriteLine($"  {reader.GetString(0),-22} {reader.GetString(1),-7} {reader.GetString(2)}");
        }

        break;
    }
    case "reset":
    {
        if (Directory.Exists(checkpointDir))
        {
            Directory.Delete(checkpointDir, recursive: true);
        }

        File.Delete(Desk.DbPath);
        Console.WriteLine("checkpoints and ledger deleted");
        break;
    }
    default:
    {
        Console.WriteLine("commands: run | resume RUN_ID | review RUN_ID | approve RUN_ID | reject RUN_ID | tick | status [RUN_ID] | ledger | reset");
        break;
    }
}

async Task Resume(string runId, bool? decision, bool timedOut, bool review = false)
{
    if (Desk.GetStatus(runId) is ("completed", string finished))
    {
        Console.WriteLine($"run {runId} already COMPLETED: {finished}");
        return;
    }

    Model.IsLive = Desk.IsLiveRun(runId);
    using var store = new FileSystemJsonCheckpointStore(new DirectoryInfo(checkpointDir));
    CheckpointManager manager = CheckpointManager.CreateJson(store);
    CheckpointInfo? latest = await manager.GetLatestCheckpointAsync(runId);
    if (latest is null)
    {
        Console.WriteLine($"no checkpoint for {runId}");
        return;
    }

    if (!review) Console.WriteLine($"resuming {runId} from checkpoint {latest.CheckpointId[..8]} (a fresh process; executors rebuilt by id)");
    await using StreamingRun run = await InProcessExecution.ResumeStreamingAsync(RefundWorkflow.Build(runId), latest, manager);
    await Drive(run, runId, decision, timedOut, review);
}

static async Task Drive(StreamingRun run, string runId, bool? decision, bool timedOut = false, bool review = false)
{
    int checkpoints = 0;
    bool keepWatching = true;
    while (keepWatching)
    {
        keepWatching = false;
        await foreach (WorkflowEvent evt in run.WatchStreamAsync(blockOnPendingRequest: false))
        {
            switch (evt)
            {
                case RequestInfoEvent request:
                {
                    if (review)
                    {
                        request.Request.TryGetDataAs(out ToolWork? parked);
                        Block call = parked!.Calls.First(c => c.Name == "issue_refund");
                        using var input = System.Text.Json.JsonDocument.Parse(call.InputJson ?? "{}");
                        var card = Desk.ApprovalRequest(runId, Desk.TicketOf(runId), input.RootElement, Desk.DaysLeft(runId, DateTimeOffset.UtcNow));
                        foreach (string line in Desk.RenderApproval(card)) Console.WriteLine(line);
                        Console.WriteLine($"  next: dotnet run -- approve {runId}   (or reject {runId})");
                        return;
                    }

                    if (decision is null)
                    {
                        Desk.SetStatus(runId, "waiting");
                        Console.WriteLine($"run {runId} PARKED waiting for approval. The process can exit; the checkpoint has it.");
                        Console.WriteLine($"  customer sees: {Desk.CustomerMessage("waiting")}");
                        Console.WriteLine($"  next: dotnet run -- review {runId}, then approve {runId}   (or reject, or tick --pretend-days 4)");
                        return;
                    }

                    request.Request.TryGetDataAs(out ToolWork? pending);
                    Console.WriteLine(timedOut
                        ? "  [event]  approval timed out: nobody answered before the deadline"
                        : $"  [event]  approval = {decision} (answering the parked request)");
                    await run.SendResponseAsync(request.Request.CreateResponse(pending! with { Approved = decision, TimedOut = timedOut }));
                    decision = null;
                    keepWatching = true;
                    break;
                }
                case SuperStepCompletedEvent step when step.CompletionInfo?.Checkpoint is not null:
                {
                    checkpoints++;
                    break;
                }
                case WorkflowOutputEvent output:
                {
                    Desk.SetStatus(runId, "completed", output.Data?.ToString());
                    Console.WriteLine($"run {runId} COMPLETED: {output.Data}  ({checkpoints} checkpoints written this process)");
                    if (Desk.Handoffs(runId).Count > 0) Console.WriteLine($"  needs a person: dotnet run -- review {runId}");
                    return;
                }
                case WorkflowErrorEvent error:
                {
                    Console.WriteLine($"workflow error: {error.Exception?.Message}");
                    return;
                }
                case ExecutorFailedEvent failed:
                {
                    Console.WriteLine($"executor {failed.ExecutorId} failed: {failed.Data}");
                    return;
                }
            }

            if (keepWatching)
            {
                break;
            }
        }
    }

    Console.WriteLine($"run {runId} idle (status {await run.GetStatusAsync()})");
}

static string Describe(System.Text.Json.JsonElement snapshot)
{
    int step = snapshot.GetProperty("stepNumber").GetInt32();
    if (!snapshot.GetProperty("stateData").TryGetProperty("AgentTurn||history", out var state))
    {
        return $"superstep {step,2}  (no history yet)";
    }

    var turns = state.GetProperty("value");
    var last = turns[turns.GetArrayLength() - 1];
    var block = last.GetProperty("blocks")[0];
    string what = block.TryGetProperty("name", out var name) && name.ValueKind == System.Text.Json.JsonValueKind.String
        ? $"{block.GetProperty("type").GetString()} {name.GetString()}"
        : block.GetProperty("type").GetString()!;
    return $"superstep {step,2}  {turns.GetArrayLength(),2} turns, last: {last.GetProperty("role").GetString()} {what}";
}

static void LoadDotEnv(string path)
{
    if (!File.Exists(path)) return;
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

string? Option(string name)
{
    int index = Array.IndexOf(args, name);
    return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
}

public partial class Program
{
    public static string StateDir =>
        Environment.GetEnvironmentVariable("DURABLE_DIR") is { Length: > 0 } dir ? dir : Path.Combine(AppContext.BaseDirectory, "..", "..", "..");

    public static string SectionDir
    {
        get
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "csharp", "DurableAgents.csproj")))
                {
                    return dir.FullName;
                }
            }

            return Directory.GetCurrentDirectory();
        }
    }
}
