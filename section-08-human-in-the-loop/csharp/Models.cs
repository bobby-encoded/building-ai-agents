using System.Text.Json;
using System.Text.RegularExpressions;
using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Models.Messages;

namespace DurableAgents;

public sealed class TransientException(int status, string message) : Exception($"{status} {message}");

public static class Retry
{
    public static async Task<T> RunAsync<T>(Func<Task<T>> work, string label, int attempts = 5, double baseSeconds = 0.2, double capSeconds = 5.0)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return await work();
            }
            catch (Exception error) when (IsTransient(error) && attempt < attempts)
            {
                double ceiling = Math.Min(capSeconds, baseSeconds * Math.Pow(2, attempt - 1));
                double delay = Random.Shared.NextDouble() * ceiling;
                Console.WriteLine($"      retry  {label}: {error.Message} -> attempt {attempt + 1} in {delay:F2}s");
                await Task.Delay(TimeSpan.FromSeconds(delay));
            }
        }
    }

    public static bool IsTransient(Exception error)
    {
        return error is TransientException
            or AnthropicRateLimitException
            or Anthropic5xxException
            or AnthropicIOException
            or TimeoutException
            or TaskCanceledException;
    }
}

public sealed record Reply(List<Block> Blocks, string StopReason);

public static partial class Model
{
    private const int MaxTokens = 16_000;

    private static readonly Dictionary<int, int> FlakyAttempts = new();

    public static bool IsLive { get; set; }

    public static Task<Reply> NextTurnAsync(List<Turn> history)
    {
        return IsLive ? LiveAsync(history) : Task.FromResult(Offline(history));
    }

    public static string? StoppedEarly(string? stopReason) => stopReason switch
    {
        "end_turn" or "tool_use" or "stop_sequence" => null,
        _ => $"Stopped: the model's reply ended with {stopReason}. A person picks this ticket up.",
    };

    private static Reply Offline(List<Turn> history)
    {
        int turn = history.Count(t => t.Role == "assistant") + 1;
        if (Chaos.Flaky)
        {
            FlakyAttempts[turn] = FlakyAttempts.GetValueOrDefault(turn) + 1;
            if (FlakyAttempts[turn] <= 2)
            {
                throw new TransientException(529, "overloaded_error (simulated)");
            }
        }

        List<Block> results = history.Where(t => t.Role == "user").SelectMany(t => t.Blocks).Where(b => b.Type == "tool_result").ToList();
        HashSet<string> done = results.Select(b => b.Name!).ToHashSet();
        string ticket = history[0].Blocks[0].Text ?? "";
        int orderId = int.Parse(OrderId().Match(ticket).Value);

        Reply Use(string name, object input)
        {
            return new Reply([new Block("tool_use", Id: $"toolu_{turn:D2}", Name: name, InputJson: JsonSerializer.Serialize(input))], "tool_use");
        }

        if (!done.Contains("lookup_order"))
        {
            return Use("lookup_order", new { order_id = orderId });
        }

        if (!done.Contains("get_refund_policy"))
        {
            return Use("get_refund_policy", new { });
        }

        if (!done.Contains("issue_refund"))
        {
            return Use("issue_refund", new { order_id = orderId, amount = Desk.TotalOf(orderId), reason = Desk.RefundReason });
        }

        Block refund = results.First(b => b.Name == "issue_refund");
        bool refundFailed = refund.IsError;
        bool already = (refund.Text ?? "").Contains("already refunded");
        if (!done.Contains("notify_customer"))
        {
            string total = Desk.TotalOf(orderId).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
            string text = already ? $"Order {orderId} is already refunded: ${total} in 5-7 business days."
                : refundFailed ? "A person will follow up on your refund." : "Your refund is on its way: 5-7 business days.";
            return Use("notify_customer", new { message = text });
        }

        string summary = already ? "The order was already refunded, so no second refund; customer told."
            : refundFailed ? "Refund was not approved; customer told a person will follow up."
            : results.First(b => b.Name == "notify_customer").IsError ? "Refunded the order. The email failed, so a person will send it."
            : "Refunded the order and emailed the customer.";
        return new Reply([new Block("text", Text: summary)], "end_turn");
    }

    private static readonly List<ToolUnion> Tools =
    [
        Tool("lookup_order", "Look up one order by numeric id. Returns item, total paid and delivery status.",
            new() { ["order_id"] = new { type = "integer", description = "Numeric order id, e.g. 3141." } }, ["order_id"]),
        Tool("get_refund_policy", "Return the refund policy. Call before issuing any refund.", new(), []),
        Tool("issue_refund", "Refund the original payment method. Irreversible; a human must approve it first.",
            new()
            {
                ["order_id"] = new { type = "integer", description = "Numeric order id." },
                ["amount"] = new { type = "number", description = "Dollars; must equal the order total." },
                ["reason"] = new { type = "string", description = "One line for the person who approves it: why this refund is right." },
            },
            ["order_id", "amount", "reason"]),
        Tool("notify_customer", "Email the customer a short message about the outcome.",
            new() { ["message"] = new { type = "string", description = "Plain-text message, under 60 words." } }, ["message"]),
    ];

    private static ToolUnion Tool(string name, string description, Dictionary<string, object> properties, string[] required)
    {
        return new ToolUnion(new Anthropic.Models.Messages.Tool
        {
            Name = name,
            Description = description,
            InputSchema = new InputSchema
            {
                Properties = properties.ToDictionary(p => p.Key, p => JsonSerializer.SerializeToElement(p.Value)),
                Required = required,
            },
        });
    }

    private static async Task<Reply> LiveAsync(List<Turn> history)
    {
        var client = new AnthropicClient();
        Message reply = await client.Messages.Create(new MessageCreateParams
        {
            Model = Environment.GetEnvironmentVariable("CLAUDE_MODEL") is { Length: > 0 } model ? model : "claude-sonnet-5-5",
            MaxTokens = MaxTokens,
            System = Desk.SystemPrompt,
            Tools = Tools,
            Messages = history.Select(ToParam).ToList(),
        });

        var blocks = new List<Block>();
        foreach (ContentBlock block in reply.Content)
        {
            if (block.TryPickText(out TextBlock? text))
            {
                blocks.Add(new Block("text", Text: text.Text));
            }
            else if (block.TryPickToolUse(out ToolUseBlock? use))
            {
                blocks.Add(new Block("tool_use", Id: use.ID, Name: use.Name, InputJson: JsonSerializer.Serialize(use.Input)));
            }
            else if (block.TryPickThinking(out ThinkingBlock? thinking))
            {
                blocks.Add(new Block("thinking", Text: thinking.Thinking, Signature: thinking.Signature));
            }
            else if (block.TryPickRedactedThinking(out RedactedThinkingBlock? redacted))
            {
                blocks.Add(new Block("redacted_thinking", Data: redacted.Data));
            }
        }

        return new Reply(blocks, reply.StopReason?.Raw() ?? "end_turn");
    }

    private static MessageParam ToParam(Turn turn)
    {
        var content = new List<ContentBlockParam>();
        foreach (Block b in turn.Blocks)
        {
            switch (b.Type)
            {
                case "text":
                    content.Add(new TextBlockParam { Text = b.Text! });
                    break;
                case "tool_use":
                    var input = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(b.InputJson ?? "{}")!;
                    content.Add(new ToolUseBlockParam { ID = b.Id!, Name = b.Name!, Input = input });
                    break;
                case "tool_result":
                    content.Add(new ToolResultBlockParam { ToolUseID = b.Id!, Content = b.Text!, IsError = b.IsError });
                    break;
                case "thinking":
                    content.Add(new ThinkingBlockParam { Thinking = b.Text!, Signature = b.Signature! });
                    break;
                case "redacted_thinking":
                    content.Add(new RedactedThinkingBlockParam { Data = b.Data! });
                    break;
            }
        }

        return turn.Role == "user" ? new UserMessageParam { Content = content } : new AssistantMessageParam { Content = content };
    }

    [GeneratedRegex(@"\d{3,}")]
    private static partial Regex OrderId();
}
