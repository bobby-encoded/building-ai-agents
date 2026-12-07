using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace LlmGateway;

public static class SseEndpoint
{
    public static readonly List<string> DisconnectLog = new();

    public static WebApplication Build(ITransport transport, int port)
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        WebApplication app = builder.Build();

        app.MapGet("/chat", (string? q, HttpContext context) =>
        {
            context.Response.Headers["X-Accel-Buffering"] = "no";
            return TypedResults.ServerSentEvents(Tokens(transport, q ?? "What is SSE?", context.RequestAborted));
        });

        return app;
    }

    private static async IAsyncEnumerable<SseItem<string>> Tokens(ITransport transport, string question, [EnumeratorCancellation] CancellationToken ct)
    {
        int chunks = 0;
        bool completed = false;
        try
        {
            await foreach (string text in transport.Stream(Models.Fast, "Answer in two sentences.", question, ct: ct))
            {
                chunks++;
                yield return new SseItem<string>(JsonSerializer.Serialize(new { text }), "token");
            }

            yield return new SseItem<string>(JsonSerializer.Serialize(new { output_tokens = transport.LastStreamUsage.OutputTokens, stop_reason = transport.LastStopReason }), "done");
            completed = true;
        }
        finally
        {
            if (!completed)
            {
                DisconnectLog.Add($"client disconnected after {chunks} chunks; upstream stream cancelled");
            }
        }
    }
}
