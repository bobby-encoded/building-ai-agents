
using System.ClientModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Anthropic;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

Console.OutputEncoding = System.Text.Encoding.UTF8;

var section = FindSection();
LoadDotEnv(Path.Combine(section, "..", ".env"));
var choice = Array.IndexOf(args, "--server") is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : "csharp";

if (args.Contains("--test")) return await Tests(section);
var local = args.Contains("--local");
if (args.Contains("--ask") && !local && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY")))
{
    Console.WriteLine("✗ --ask needs ANTHROPIC_API_KEY (put it in .env at the repo root), or add --local for Ollama");
    return 1;
}
var started = Stopwatch.StartNew();
McpClient client;
try { client = await McpClient.CreateAsync(Transport(section, choice)); }
catch (Exception) when (RefusalNotes.Refused.Count > 0)
{
    Console.WriteLine($"refused: {RefusalNotes.Refused[^1]}");
    return 1;
}
await using var _ = client;
if (Array.IndexOf(args, "--ask") is var a and >= 0) await Ask(client, args[a + 1], local);
else if (args.Contains("--bench")) await Bench(client, started, choice == "http" ? "a server over HTTP" : $"{choice} server over stdio");
else await Tour(client);
return 0;

static IClientTransport Transport(string section, string choice) => choice switch
{
    "python" => new StdioClientTransport(new() { Name = "python server", Command = "uv",
        Arguments = ["run", "--quiet", "--directory", Path.Combine(section, "python"), "server.py"] }),
    "http" => new HttpClientTransport(new()
    {
        Endpoint = new Uri(Environment.GetEnvironmentVariable("MCP_URL") is { Length: > 0 } u ? u : "http://127.0.0.1:8000/mcp"),
        AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {Environment.GetEnvironmentVariable("MCP_TOKEN")}" },
    }, new HttpClient(new RefusalNotes { InnerHandler = new HttpClientHandler() }), null, ownsHttpClient: true),
    _ => new StdioClientTransport(new() { Name = "csharp server", Command = "dotnet",
        Arguments = ["run", "--no-build", "--project", Path.Combine(section, "csharp", "server")] }),
};

static async Task Bench(McpClient client, Stopwatch started, string label, int calls = 50)
{
    var connectMs = started.Elapsed.TotalMilliseconds;
    var tools = await client.ListToolsAsync();
    var listing = JsonSerializer.Serialize(tools.Select(t => t.ProtocolTool));
    var args = new Dictionary<string, object?> { ["order_id"] = 3141 };
    await client.CallToolAsync("lookup_order", args);
    var timer = Stopwatch.StartNew();
    for (var n = 0; n < calls; n++) await client.CallToolAsync("lookup_order", args);
    Console.WriteLine($"BENCH  {label}");
    Console.WriteLine($"  start + connect   {connectMs:0} ms");
    Console.WriteLine($"  lookup_order      {timer.Elapsed.TotalMilliseconds / calls:0.00} ms per call (mean of {calls})");
    Console.WriteLine($"  tool list         {listing.Length} characters, about {listing.Length / 4} tokens on every model call");
}

static async Task<int> Tests(string section)
{
    string[] expected =
    [
        "CONNECTED  ladle-and-loom-support 1.0.0, MCP protocol 2026-07-28",
        "issue_refund(order_id, amount)  readOnly=False, destructive=True",
        "Order 2718 doesn't qualify: In transit, expected Friday.",
        "Amount 10.00 doesn't match the order total 64.50.",
        "[ok] Refund of $64.50 issued for order 3141. Reference RF-3141.",
        "Order 3141 was already refunded. Don't retry: one refund per order.",
        "Order 9999 not found.",
        "support://policies/refund  text/plain",
        "handle_ticket(ticket)",
    ];
    var serverProject = Path.Combine(section, "csharp", "server");
    if (!File.Exists(Path.Combine(serverProject, "bin", "Debug", "net11.0", "ShopServer.dll")))
    {
        Console.WriteLine("(building the C# server once: dotnet build csharp/server)");
        using var build = Process.Start(new ProcessStartInfo("dotnet", ["build", "--nologo", "-v", "q", serverProject]) { RedirectStandardOutput = true })!;
        await build.StandardOutput.ReadToEndAsync();
        await build.WaitForExitAsync();
    }

    async Task<string> TourOutput(IClientTransport transport)
    {
        var stdout = Console.Out;
        var captured = new StringWriter();
        Console.SetOut(captured);
        try { await using var c = await McpClient.CreateAsync(transport); await Tour(c); }
        finally { Console.SetOut(stdout); }
        return captured.ToString();
    }

    async Task Check(string name, IClientTransport transport)
    {
        var text = await TourOutput(transport);
        foreach (var line in expected)
            if (!text.Contains(line)) throw new Exception($"{name} server: missing '{line}'");
        if (text.Split("[ok]").Length - 1 != 2) throw new Exception($"{name} server: expected exactly 2 ok calls");
    }

    await Check("csharp", Transport(section, "csharp"));
    Console.WriteLine("✓ test_csharp_server_enforces_every_rule");


    async Task<(int Status, string Body)> Post(string url, string? bearer, string tool = "lookup_order")
    {
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent($"{{\"jsonrpc\": \"2.0\", \"id\": 1, \"method\": \"tools/call\", \"params\": {{\"name\": \"{tool}\", \"arguments\": {{}}}}}}",
                System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (bearer is not null) request.Headers.Authorization = new("Bearer", bearer);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        var body = (int)response.StatusCode is 401 or 403 ? await response.Content.ReadAsStringAsync() : "";
        return ((int)response.StatusCode, body);
    }

    async Task CheckTokens(string name, string url)
    {
        const string key = "test-token";
        void Expect(bool ok, string what) { if (!ok) throw new Exception($"{name}: {what}"); }
        Expect((await Post(url, null)).Status == 401, "answered without a token");
        Expect((await Post(url, key)).Status is not (401 or 403), "refused the shared token");
        var (status, body) = await Post(url, TestToken.Make(key, "orders:read", aud: "billing-api"));
        Expect(status == 401 && body.Contains("not issued for this server"), $"wrong audience got {status} {body}");
        (status, body) = await Post(url, TestToken.Make(key, "orders:read refunds:write", minutes: -1));
        Expect(status == 401 && body.Contains("token expired"), $"expired token got {status} {body}");
        Expect((await Post(url, TestToken.Make("someone-elses-key", "orders:read refunds:write"))).Status == 401, "a token signed with another key got in");
        var readOnly = TestToken.Make(key, "orders:read");
        Expect((await Post(url, readOnly)).Status is not (401 or 403), "a read-only token can't look up");
        (status, body) = await Post(url, readOnly, "issue_refund");
        Expect(status == 403 && body.Contains("insufficient_scope"), $"read-only token refunded? {status} {body}");
        Environment.SetEnvironmentVariable("MCP_URL", url);
        Environment.SetEnvironmentVariable("MCP_TOKEN", readOnly);
        var text = await TourOutput(Transport(section, "http"));
        Expect(text.Split("[refused] HTTP 403 insufficient_scope: issue_refund needs the refunds:write scope").Length - 1 == 4, text);
        Expect(text.Contains("[ok] Order 3141"), text);
    }

    (string Name, string Command, string[] Args)[] httpServers =
    [
        ("csharp", "dotnet", ["run", "--no-build", "--project", serverProject, "--", "--http"]),
        ("python", "uv", ["run", "--quiet", "--directory", Path.Combine(section, "python"), "server.py", "--http"]),
    ];
    foreach (var (name, command, commandArgs) in httpServers)
    {
        var port = FreePort();
        var start = new ProcessStartInfo(command, commandArgs) { RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment["MCP_TOKEN"] = "test-token";
        start.Environment["MCP_PORT"] = port.ToString(CultureInfo.InvariantCulture);
        using var server = Process.Start(start)!;
        try
        {
            var url = $"http://127.0.0.1:{port}/mcp";
            for (var n = 0; n < 100 && !Listening(port); n++) await Task.Delay(100);
            await CheckTokens(name, url);
            Environment.SetEnvironmentVariable("MCP_TOKEN", TestToken.Make("test-token", "orders:read refunds:write"));
            await Check("http", Transport(section, "http"));
        }
        finally { server.Kill(entireProcessTree: true); }
    }
    Console.WriteLine("✓ test_http_servers_check_every_token");

    if (FinalLine(ChatFinishReason.Stop, "Refunded.") != "agent: Refunded."
        || FinalLine(ChatFinishReason.Length, "Refun") != "stopped: the reply hit max_tokens and was cut off")
        throw new Exception("a cut-off reply was printed as the answer");
    Console.WriteLine("✓ test_only_a_finished_reply_is_the_answer");

    await Check("python", Transport(section, "python"));
    Console.WriteLine("✓ test_python_server_enforces_every_rule");

    if (TestToken.Make("test-token", "orders:read", now: 1765000000) != "eyJhdWQiOiJsYWRsZS1hbmQtbG9vbS1tY3AiLCJzY29wZSI6Im9yZGVyczpyZWFkIiwiZXhwIjoxNzY1MDAwOTAwfQ"
        + ".ppWB4rvoxmCPHBti2Q-JTgyH9mMAZXt948rViYpAVqk")
        throw new Exception("the C# token doesn't match the Python one");
    Console.WriteLine("✓ test_token_format_is_the_same_in_both_languages");
    Console.WriteLine("5 passed");
    return 0;
}

static int FreePort()
{
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    return ((IPEndPoint)listener.LocalEndpoint).Port;
}

static bool Listening(int port)
{
    try { using var probe = new TcpClient(); probe.Connect(IPAddress.Loopback, port); return true; }
    catch (SocketException) { return false; }
}

static string Py(object? v) => v switch
{
    double d when d == Math.Floor(d) => d.ToString("0.0", CultureInfo.InvariantCulture),
    double d => d.ToString("R", CultureInfo.InvariantCulture),
    _ => Convert.ToString(v, CultureInfo.InvariantCulture) ?? "",
};

static string Args(Dictionary<string, object?> args) => "{" + string.Join(", ", args.Select(kv => $"\"{kv.Key}\": {Py(kv.Value)}")) + "}";

static string Bool(bool? b) => b is null ? "None" : b.Value ? "True" : "False";

static async Task Call(McpClient client, string name, Dictionary<string, object?> args)
{
    CallToolResult result;
    try { result = await client.CallToolAsync(name, args); }
    catch (Exception) when (RefusalNotes.Refused.Count > 0)
    {
        Console.WriteLine($"  {name}({Args(args)}) -> [refused] {RefusalNotes.Refused[^1]}");
        RefusalNotes.Refused.RemoveAt(RefusalNotes.Refused.Count - 1);
        return;
    }
    var text = string.Join(" ", result.Content.OfType<TextContentBlock>().Select(b => b.Text));
    Console.WriteLine($"  {name}({Args(args)}) -> [{(result.IsError == true ? "error" : "ok")}] {text}");
}

static async Task Tour(McpClient client)
{
    Console.WriteLine($"CONNECTED  {client.ServerInfo?.Name} {client.ServerInfo?.Version}, MCP protocol {client.NegotiatedProtocolVersion}");
    Console.WriteLine("TOOLS (the model calls these)");
    foreach (var tool in await client.ListToolsAsync())
    {
        var parameters = tool.JsonSchema.TryGetProperty("properties", out var props)
            ? string.Join(", ", props.EnumerateObject().Select(p => p.Name)) : "";
        var h = tool.ProtocolTool.Annotations;
        Console.WriteLine($"  {tool.Name}({parameters})  " + (h is null ? "no annotations" : $"readOnly={Bool(h.ReadOnlyHint)}, destructive={Bool(h.DestructiveHint)}"));
    }
    Console.WriteLine("RESOURCES (the app loads these)");
    foreach (var res in await client.ListResourcesAsync()) Console.WriteLine($"  {res.Uri}  {res.MimeType}");
    var policy = ((TextResourceContents)(await client.ReadResourceAsync("support://policies/refund")).Contents[0]).Text ?? "";
    Console.WriteLine($"  read -> {policy[..60]}...");
    Console.WriteLine("PROMPTS (the user picks these)");
    foreach (var prompt in await client.ListPromptsAsync())
        Console.WriteLine($"  {prompt.Name}({string.Join(", ", prompt.ProtocolPrompt.Arguments?.Select(x => x.Name) ?? [])})");
    var rendered = await client.GetPromptAsync("handle_ticket", new Dictionary<string, object?> { ["ticket"] = "Order 3141 arrived cracked." });
    Console.WriteLine($"  get -> {((TextContentBlock)rendered.Messages[0].Content).Text.Split('\n')[0]}");
    Console.WriteLine("CALLS (every rule is enforced by the server)");
    await Call(client, "lookup_order", new() { ["order_id"] = 3141 });
    await Call(client, "issue_refund", new() { ["order_id"] = 2718, ["amount"] = 119.0 });
    await Call(client, "issue_refund", new() { ["order_id"] = 3141, ["amount"] = 10.0 });
    await Call(client, "issue_refund", new() { ["order_id"] = 3141, ["amount"] = 64.5 });
    await Call(client, "issue_refund", new() { ["order_id"] = 3141, ["amount"] = 64.5 });
    await Call(client, "lookup_order", new() { ["order_id"] = 9999 });
}


static async Task Ask(McpClient client, string question, bool local)
{
    var tools = (await client.ListToolsAsync())
        .Select(t => t.ProtocolTool.Annotations?.DestructiveHint == true ? new ApprovalRequiredAIFunction(t) : (AITool)t).ToList();
    var localModel = Environment.GetEnvironmentVariable("LOCAL_MODEL") is { Length: > 0 } lm ? lm : "gemma4:e4b-it-q4_K_M";
    var localUrl = Environment.GetEnvironmentVariable("LOCAL_BASE_URL") is { Length: > 0 } lu ? lu : "http://127.0.0.1:11434/v1";
    IChatClient inner = local
        ? new OpenAI.Chat.ChatClient(localModel, new ApiKeyCredential("ollama"), new OpenAI.OpenAIClientOptions { Endpoint = new Uri(localUrl) }).AsIChatClient()
        : new AnthropicClient().AsIChatClient(Environment.GetEnvironmentVariable("CLAUDE_MODEL") is { Length: > 0 } m ? m : "claude-sonnet-5-5", 16_000);
    using var chat = inner.AsBuilder().UseFunctionInvocation().Build();
    var options = new ChatOptions { Tools = tools };
    var messages = new List<ChatMessage> { new(ChatRole.User, question) };
    Console.WriteLine($"customer: {question}" + (local ? $"   (local model: {localModel})" : ""));

    var response = await chat.GetResponseAsync(messages, options);
    messages.AddRange(response.Messages);
    for (var pending = Pending(response); pending.Count > 0; pending = Pending(response))
    {
        foreach (var request in pending)
        {
            var call = (FunctionCallContent)request.ToolCall;
            var refused = Approve(call.Name, JsonSerializer.Serialize(call.Arguments));
            messages.Add(new ChatMessage(ChatRole.User, [refused is null ? request.CreateResponse(approved: true)
                : request.CreateResponse(approved: false, reason: refused)]));
        }
        response = await chat.GetResponseAsync(messages, options);
        messages.AddRange(response.Messages);
    }
    foreach (var call in messages.SelectMany(x => x.Contents).OfType<FunctionCallContent>())
        Console.WriteLine($"  {call.Name}({JsonSerializer.Serialize(call.Arguments)})");
    Console.WriteLine(FinalLine(response.FinishReason, response.Text));
}

static string FinalLine(ChatFinishReason? reason, string text) =>
    reason == ChatFinishReason.Length ? "stopped: the reply hit max_tokens and was cut off"
    : reason == ChatFinishReason.ContentFilter ? "stopped: the model declined to answer"
    : $"agent: {text}";

static List<ToolApprovalRequestContent> Pending(ChatResponse response) =>
    response.Messages.SelectMany(m => m.Contents).OfType<ToolApprovalRequestContent>().ToList();

static string? Approve(string name, string arguments)
{
    if (Environment.GetEnvironmentVariable("AUTO_APPROVE") == "1")
    {
        Console.WriteLine($"  (auto-approved {name}: AUTO_APPROVE=1)");
        return null;
    }
    if (Console.IsInputRedirected)
    {
        Console.WriteLine($"  (no terminal to ask in: {name} not approved. Set AUTO_APPROVE=1 to approve without asking)");
        return "Not approved: no person was there to ask. Don't retry it.";
    }
    Console.Write($"  Approve {name}({arguments})? [y/N] ");
    return Console.ReadLine()?.Trim().Equals("y", StringComparison.OrdinalIgnoreCase) == true
        ? null : "A person rejected this call. Don't retry it.";
}

static string FindSection()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null && dir.Name != "section-07-mcp") dir = dir.Parent;
    return dir?.FullName ?? throw new InvalidOperationException("run from inside section-07-mcp");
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
        if (value.Length > 0 && Environment.GetEnvironmentVariable(key) is null) Environment.SetEnvironmentVariable(key, value);
    }
}

sealed class RefusalNotes : DelegatingHandler
{
    public static readonly List<string> Refused = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            string error = "", description = "";
            try
            {
                using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
                error = body.RootElement.GetProperty("error").GetString() ?? "";
                description = body.RootElement.GetProperty("error_description").GetString() ?? "";
            }
            catch (Exception e) when (e is JsonException or KeyNotFoundException) { }
            Refused.Add($"HTTP {(int)response.StatusCode} {error}: {description}");
        }
        return response;
    }
}
