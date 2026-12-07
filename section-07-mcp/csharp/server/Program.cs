
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

Console.OutputEncoding = System.Text.Encoding.UTF8;

static void Configure(IMcpServerBuilder mcp) => mcp
    .WithTools<ShopTools>()
    .WithResources<ShopResources>()
    .WithPrompts<ShopPrompts>()
    .WithRequestFilters(filters => filters.AddCallToolFilter(next => async (request, cancel) =>
    {
        try { return await next(request, cancel); }
        catch (McpException refusal)
        {
            var tool = request.Params?.Name ?? "?";
            ShopData.Audit($"refused {tool}: {refusal.Message}");
            return new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = $"An error occurred invoking '{tool}': {refusal.Message}" }] };
        }
    }));

static void Options(ModelContextProtocol.Server.McpServerOptions o)
{
    o.ServerInfo = new() { Name = "ladle-and-loom-support", Version = "1.0.0" };
    o.ServerInstructions = "Ladle & Loom support tools. Look up the order and read the policy before refunding.";
}

if (args.FirstOrDefault() == "token")
{
    var key = Environment.GetEnvironmentVariable("MCP_TOKEN");
    if (string.IsNullOrEmpty(key))
    {
        Console.Error.WriteLine("✗ set MCP_TOKEN: it's the key the server checks signatures with");
        return 1;
    }
    string Arg(string name, string fallback) => Array.IndexOf(args, name) is var n and >= 0 && n + 1 < args.Length ? args[n + 1] : fallback;
    Console.WriteLine(TestToken.Make(key, Arg("--scope", "orders:read"), Arg("--aud", TestToken.Audience), int.Parse(Arg("--minutes", "15"))));
    return 0;
}

if (!args.Contains("--http"))
{
    var builder = Host.CreateApplicationBuilder(args);
    builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
    builder.Logging.SetMinimumLevel(LogLevel.Warning);
    Configure(builder.Services.AddMcpServer(Options).WithStdioServerTransport());
    await builder.Build().RunAsync();
    return 0;
}

var token = Environment.GetEnvironmentVariable("MCP_TOKEN");
if (string.IsNullOrEmpty(token))
{
    Console.Error.WriteLine("✗ --http needs MCP_TOKEN: a network server without auth lets anyone issue refunds");
    return 1;
}
var port = Environment.GetEnvironmentVariable("MCP_PORT") is { Length: > 0 } p ? p : "8000";
var web = WebApplication.CreateBuilder(args);
web.Logging.SetMinimumLevel(LogLevel.Warning);
web.WebHost.UseUrls($"http://127.0.0.1:{port}");
Configure(web.Services.AddMcpServer(Options).WithHttpTransport());
var app = web.Build();
app.Use(async (context, next) =>
{
    context.Request.EnableBuffering();
    var body = await new StreamReader(context.Request.Body, leaveOpen: true).ReadToEndAsync();
    context.Request.Body.Position = 0;
    var (status, error, description) = CheckRequest(context.Request.Headers.Authorization.ToString(), body, token,
        DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    if (status != 200)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        context.Response.Headers.WWWAuthenticate = $"Bearer error=\"{error}\"" + (status == 403 ? ", scope=\"refunds:write\"" : "");
        await context.Response.WriteAsync($"{{\"error\": \"{error}\", \"error_description\": \"{description}\"}}");
        return;
    }
    await next();
});
app.MapMcp("/mcp");
await app.RunAsync();
return 0;

static (int Status, string Error, string Description) CheckRequest(string authorization, string body, string key, long now)
{
    if (CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(authorization), Encoding.UTF8.GetBytes($"Bearer {key}")))
        return (200, "", "");
    var claims = TestToken.Read(authorization.StartsWith("Bearer ") ? authorization["Bearer ".Length..] : authorization, key);
    if (claims is not { } c) return (401, "invalid_token", "no token, or not signed by our key");
    if (!c.TryGetProperty("aud", out var aud) || aud.GetString() != TestToken.Audience)
        return (401, "invalid_token", "token was not issued for this server");
    if (!c.TryGetProperty("exp", out var exp) || exp.GetInt64() < now)
        return (401, "invalid_token", "token expired");
    var wantsRefund = false;
    try
    {
        using var message = JsonDocument.Parse(body.Length > 0 ? body : "{}");
        var root = message.RootElement;
        wantsRefund = root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("method", out var method) && method.GetString() == "tools/call"
            && root.TryGetProperty("params", out var prms) && prms.TryGetProperty("name", out var name) && name.GetString() == "issue_refund";
    }
    catch (JsonException) { }
    var scopes = c.TryGetProperty("scope", out var scope) ? (scope.GetString() ?? "").Split(' ') : [];
    if (wantsRefund && !scopes.Contains("refunds:write"))
        return (403, "insufficient_scope", "issue_refund needs the refunds:write scope");
    return (200, "", "");
}
