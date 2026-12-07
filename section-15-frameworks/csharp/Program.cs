
using System.Text.Json;
using Anthropic;
using Frameworks;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

Console.OutputEncoding = System.Text.Encoding.UTF8;

if (args.Contains("--test")) return await Tests.RunAll();
LoadDotEnv(FindRepoRoot() is { } root ? Path.Combine(root, ".env") : null);
var live = args.Contains("--live");
if (live && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY")))
{
    Console.WriteLine("✗ --live needs ANTHROPIC_API_KEY (put it in .env at the repo root)");
    return 1;
}
const string Ticket = "Order 3141 arrived cracked, refund please.";
Console.WriteLine($"Microsoft Agent Framework · {(live ? "live" : "offline stand-in model")}\n  ticket    {Ticket}");
Console.WriteLine($"  answer    {await RefundAgent.Run(Ticket, approve: !args.Contains("--reject"), live, Console.WriteLine)}");
Console.WriteLine($"  refunds   {(Shop.Refunds.Count > 0 ? "['" + string.Join("', '", Shop.Refunds) + "']" : "none")}");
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

static string? FindRepoRoot()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null && !File.Exists(Path.Combine(dir.FullName, ".env.example"))) dir = dir.Parent;
    return dir?.FullName;
}

namespace Frameworks
{
    public static class RefundAgent
    {
        public static async Task<string> Run(string ticket, bool approve, bool live, Action<string> log)
        {
            IChatClient model = live
                ? new AnthropicClient().AsIChatClient(Environment.GetEnvironmentVariable("CLAUDE_MODEL") is { Length: > 0 } m ? m : "claude-sonnet-5-5", 1024)
                : new OfflineChatClient();
            AIAgent agent = new ChatClientAgent(model, instructions: Shop.Instructions, name: "LadleAndLoomSupport", tools: Tools());
            var session = await agent.CreateSessionAsync();
            var decisions = new Dictionary<string, string>();
            var response = await agent.RunAsync(ticket, session);
            var history = new List<ChatMessage>(response.Messages);
            while (response.Messages.SelectMany(x => x.Contents).OfType<ToolApprovalRequestContent>().ToList() is { Count: > 0 } pending)
            {
                var answers = pending.Select(p =>
                {
                    decisions[((FunctionCallContent)p.ToolCall).CallId] = approve ? "approved" : "rejected";
                    return (AIContent)p.CreateResponse(approve);
                }).ToList();
                response = await agent.RunAsync(new ChatMessage(ChatRole.User, answers), session);
                history.AddRange(response.Messages);
            }
            var outputs = history.SelectMany(x => x.Contents).OfType<FunctionResultContent>()
                .GroupBy(r => r.CallId).ToDictionary(g => g.Key, g => g.Last().Result?.ToString() ?? "");
            foreach (var call in history.SelectMany(x => x.Contents).OfType<FunctionCallContent>().DistinctBy(c => c.CallId))
            {
                if (decisions.TryGetValue(call.CallId, out var d)) log($"  approval  {call.Name} -> {d} by a person");
                log($"  tool      {call.Name}({Py(call.Arguments)}) -> {outputs.GetValueOrDefault(call.CallId, "")}");
            }
            return response.Text;
        }

        public static List<AITool> Tools() =>
        [
            AIFunctionFactory.Create(Shop.LookupOrder, "lookup_order"),
            AIFunctionFactory.Create(Shop.GetRefundPolicy, "get_refund_policy"),
            new ApprovalRequiredAIFunction(AIFunctionFactory.Create(Shop.IssueRefund, "issue_refund")),
        ];

        static string Py(IDictionary<string, object?>? args) => "{" + string.Join(", ", (args ?? new Dictionary<string, object?>()).Select(kv =>
            $"'{kv.Key}': {(kv.Value is JsonElement e ? e.GetRawText() : Convert.ToString(kv.Value, System.Globalization.CultureInfo.InvariantCulture))}")) + "}";
    }

    public sealed class OfflineChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default)
        {
            var list = messages.ToList();
            var ticket = list.First(m => m.Role == ChatRole.User && !string.IsNullOrEmpty(m.Text)).Text;
            var names = list.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToDictionary(c => c.CallId, c => c.Name);
            var done = list.SelectMany(m => m.Contents).OfType<FunctionResultContent>()
                .ToDictionary(r => names[r.CallId], r => r.Result?.ToString() ?? "");
            var step = Shop.NextStep(ticket, done);
            ChatMessage reply = step is ValueTuple<string, Dictionary<string, object?>> call
                ? new(ChatRole.Assistant, [new FunctionCallContent($"call_{done.Count}", call.Item1, call.Item2)])
                : new(ChatRole.Assistant, (string)step);
            return Task.FromResult(new ChatResponse(reply));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            foreach (var u in (await GetResponseAsync(messages, options, ct)).ToChatResponseUpdates()) yield return u;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => serviceType.IsInstanceOfType(this) ? this : null;
        public void Dispose() { }
    }
}
