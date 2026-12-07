
using System.Text.RegularExpressions;
using Anthropic;
using Anthropic.Models.Messages;

namespace WorkflowPatterns;

public enum Tier { Fast, Smart }

public sealed record Call(Tier Tier, string System, string User, string Reply);

public interface ILlm
{
    List<Call> Calls { get; }
    Task<string> Ask(string system, string user, Tier tier = Tier.Smart);
}

public sealed class ClaudeLlm : ILlm
{
    const int MaxTokens = 4_000;
    private readonly AnthropicClient client = new();
    public List<Call> Calls { get; } = [];

    private static string Model(Tier tier) => tier == Tier.Smart
        ? Environment.GetEnvironmentVariable("CLAUDE_MODEL") is { Length: > 0 } s ? s : "claude-sonnet-5-5"
        : Environment.GetEnvironmentVariable("CLAUDE_FAST_MODEL") is { Length: > 0 } f ? f : "claude-haiku-5-5";

    public async Task<string> Ask(string system, string user, Tier tier = Tier.Smart)
    {
        Message message = await client.Messages.Create(new MessageCreateParams
        {
            Model = Model(tier), MaxTokens = MaxTokens, System = system,
            Messages = [new UserMessageParam { Content = user }],
        });
        if (message.StopReason?.Raw() == "max_tokens")
            throw new InvalidOperationException($"the {tier.ToString().ToLowerInvariant()} model was cut off at max_tokens={MaxTokens}; raise MaxTokens");
        var text = string.Join("", message.Content.Select(b => b.TryPickText(out TextBlock? t) ? t.Text : "")).Trim();
        lock (Calls) Calls.Add(new Call(tier, system, user, text));
        return text;
    }
}

public sealed partial class OfflineLlm : ILlm
{
    public static readonly Regex ClaimedAction = new(
        @"\b(?:we've|we have|i've|i have|has been|have been|was|were)\s+(?:\w+\s+)?"
        + @"(?:refunded|issued|processed|sent|cancell?ed|credited|replaced)\b", RegexOptions.IgnoreCase);

    private int votes;
    public List<Call> Calls { get; } = [];

    public async Task<string> Ask(string system, string user, Tier tier = Tier.Smart)
    {
        string reply;
        lock (Calls)
        {
            reply = Answer(system.ToLowerInvariant(), user, system);
            Calls.Add(new Call(tier, system, user, reply));
        }
        await Task.Yield();
        return reply;
    }

    private string Answer(string s, string user, string system)
    {
        var u = user.ToLowerInvariant();
        if (s.Contains("extract"))
        {
            var order = Regex.Match(user, @"\b(\d{4})\b");
            var issue = Regex.IsMatch(u, "broken|cracked|damaged") ? "damaged"
                : Regex.IsMatch(u, "where|late|hasn't arrived|not arrived") ? "late" : "other";
            return $"{{\"order_id\": {(order.Success ? order.Groups[1].Value : "null")}, \"issue\": \"{issue}\"}}";
        }
        if (s.Contains("classify"))
        {
            if (Regex.IsMatch(u, "charged|refund|money back")) return "refund";
            if (Regex.IsMatch(u, "crash|error|log in")) return "technical";
            return "general";
        }
        if (s.Contains("safe or unsafe"))
            return Regex.IsMatch(u, @"\d{4} \d{4} \d{4} \d{4}|password") ? "UNSAFE" : "SAFE";
        if (s.Contains("yes or no"))
        {
            votes++;
            var urgent = Regex.IsMatch(u, "down|asap|losing");
            return votes % 3 == 0 ? "NO" : urgent ? "YES" : "NO";
        }
        if (s.Contains("json array"))
        {
            var changes = Regex.Match(user, "Changes: (.*)$").Groups[1].Value.TrimEnd('.').Split("; ");
            return "[" + string.Join(", ", changes.Select(c => $"\"Explain this change for users: {c}\"")) + "]";
        }
        if (s.Contains("only this subtask"))
        {
            var change = system.Split("Explain this change for users: ")[1].Trim();
            return $"- {char.ToUpperInvariant(change[0])}{change[1..]}.";
        }
        if (s.Contains("combine")) return "What's new in v2.0\n" + user.Replace("\n\n---\n\n", "\n");
        if (s.Contains("review support replies"))
        {
            if (ClaimedAction.IsMatch(user))
                return "FAIL: don't say the refund already happened; no tool call made it. Say a person approves it first.";
            var missing = new List<string>();
            if (!user.Contains('$')) missing.Add("the refund amount");
            if (!user.Contains("5-7 business days")) missing.Add("when the money arrives (5-7 business days)");
            return missing.Count == 0 ? "PASS" : "FAIL: add " + string.Join(" and ", missing);
        }
        if (s.Contains("empathetic"))
        {
            var prevMatch = Regex.Match(user, "Your previous draft: (.*)");
            var feedbackMatch = Regex.Match(user, "Feedback: (.*)");
            var prev = prevMatch.Success ? prevMatch.Groups[1].Value : "";
            var feedback = feedbackMatch.Success ? feedbackMatch.Groups[1].Value : "";
            var reply = "Sorry your order arrived broken.";
            if (prev.Contains('$') || feedback.Contains("refund amount")) reply += " Once a person on our team approves it, we'll refund the full $64.50.";
            if (feedback.Contains("5-7") && prev.Contains('$')) reply += " It reaches your card in 5-7 business days.";
            return reply;
        }
        if (s.Contains("draft"))
        {
            var facts = System.Text.Json.JsonDocument.Parse(user).RootElement;
            var issue = facts.GetProperty("issue").GetString();
            return $"Hi, thanks for writing about order {facts.GetProperty("order_id").GetInt32()}. " + issue switch
            {
                "damaged" => "I'm sorry it arrived damaged. I've passed it to our refunds team, who reply within a day.",
                "late" => "It's on its way and should reach you by Friday.",
                _ => "A person from our team will reply today.",
            };
        }
        var desk = Regex.Match(s, @"you are the (\w+) desk");
        if (desk.Success)
        {
            var name = desk.Groups[1].Value;
            return $"[{name} desk] " + name switch
            {
                "refund" => "I can see the double charge. One payment will be refunded within 5-7 business days.",
                "technical" => "1) Update the app. 2) Sign out and back in. 3) If it still crashes, send us the error text.",
                _ => "Yes, we ship to Canada. Delivery takes 5-8 business days.",
            };
        }
        if (s.Contains("support reply")) return "Thanks for getting in touch. Here's what we can do.";
        return "(stand-in has no rule for this prompt)";
    }
}
