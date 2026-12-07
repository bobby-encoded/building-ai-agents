
using System.Text.Json;

namespace WorkflowPatterns;

public delegate void Log(string label, string text);

public static class Patterns
{
    public static string Unfence(string raw) =>
        System.Text.RegularExpressions.Regex.Replace(raw.Trim(), @"^```(?:json)?\s*|\s*```$", "");

    public static string? GateFacts(string raw)
    {
        try
        {
            var facts = JsonDocument.Parse(raw).RootElement;
            return facts.TryGetProperty("order_id", out var id) && id.ValueKind == JsonValueKind.Number
                ? null : "no order number in the message";
        }
        catch (JsonException)
        {
            return "the extractor didn't return JSON";
        }
    }

    public static string? GateReply(string reply, int orderId)
    {
        var words = reply.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        if (words > 80) return $"too long ({words} words)";
        if (!reply.Contains(orderId.ToString())) return "doesn't mention the order number";
        if (reply.Contains("guarantee", StringComparison.OrdinalIgnoreCase)) return "makes a guarantee";
        return null;
    }

    public static async Task<string> Chain(ILlm llm, string ticket, Log log)
    {
        var raw = await llm.Ask("Extract the order number and the issue from the customer message. Reply with JSON only: "
            + "{\"order_id\": number or null, \"issue\": \"damaged\" | \"late\" | \"other\"}.", ticket, Tier.Fast);
        log("extract", raw);
        raw = Unfence(raw);
        if (GateFacts(raw) is { } problem)
        {
            log("gate 1", $"STOP: {problem}");
            return "Could you share your order number? It's in your confirmation email.";
        }
        log("gate 1", "ok");

        var orderId = JsonDocument.Parse(raw).RootElement.GetProperty("order_id").GetInt32();
        var reply = await llm.Ask("Draft a short, friendly reply (under 80 words) from these facts. "
            + "Mention the order number. Never guarantee dates.", raw, Tier.Smart);
        log("draft", reply);
        if (GateReply(reply, orderId) is { } issue)
        {
            log("gate 2", $"STOP: {issue} -> a person reviews it");
            return "(held for a person to review)";
        }
        log("gate 2", "ok");
        return reply;
    }

    public static readonly Dictionary<string, (string System, Tier Tier)> Handlers = new()
    {
        ["refund"] = ("You are the refund desk. Be precise about money and timing.", Tier.Smart),
        ["technical"] = ("You are the technical desk. Give numbered troubleshooting steps.", Tier.Smart),
        ["general"] = ("You are the general desk. Answer briefly.", Tier.Fast),
    };

    public static async Task<string> Route(ILlm llm, string ticket, Log log)
    {
        var label = (await llm.Ask("Classify the support ticket. Reply with exactly one word: refund, technical, or general.",
            ticket, Tier.Fast)).Trim().ToLowerInvariant().Trim('.');
        var (system, tier) = Handlers.GetValueOrDefault(label, Handlers["general"]);
        log("route", $"{label} -> {tier.ToString().ToLowerInvariant()} model");
        var reply = await llm.Ask(system, ticket, tier);
        log("reply", reply);
        return reply;
    }

    public static async Task<string> Sectioning(ILlm llm, string ticket, Log log)
    {
        var verdict = llm.Ask("Is it safe to answer this message automatically? Reply SAFE or UNSAFE only. "
            + "UNSAFE if it contains a card number or a password.", ticket, Tier.Fast);
        var answer = llm.Ask("Write a short support reply to the message.", ticket, Tier.Smart);
        await Task.WhenAll(verdict, answer);
        log("guardrail", verdict.Result);
        var final = verdict.Result.StartsWith("UNSAFE") ? "Held for a person: the message contains sensitive data." : answer.Result;
        log("final", final);
        return final;
    }

    public static async Task<bool> Vote(ILlm llm, string ticket, Log log, int voters = 3)
    {
        var votes = await Task.WhenAll(Enumerable.Range(0, voters).Select(_ =>
            llm.Ask("Is this support ticket urgent (business impact right now)? Answer YES or NO only.", ticket, Tier.Fast)));
        var yes = votes.Count(v => v.Trim().ToUpperInvariant().StartsWith("YES"));
        var urgent = yes * 2 > voters;
        log("votes", string.Join(", ", votes.Select(v => v.Trim())));
        log("decision", $"{(urgent ? "URGENT" : "normal queue")} ({yes}/{voters})");
        return urgent;
    }

    public static List<string> ParsePlan(string raw, int maxTasks = 5)
    {
        var text = raw.Trim();
        if (text.StartsWith("```json")) text = text[7..];
        else if (text.StartsWith("```")) text = text[3..];
        if (text.EndsWith("```")) text = text[..^3];
        var root = JsonDocument.Parse(text.Trim()).RootElement;
        if (root.ValueKind != JsonValueKind.Array || root.EnumerateArray().Any(e => e.ValueKind != JsonValueKind.String))
            throw new ArgumentException("plan must be a JSON array of strings");
        return root.EnumerateArray().Select(e => e.GetString()!).Take(maxTasks).ToList();
    }

    public static async Task<string> Orchestrate(ILlm llm, string request, Log log)
    {
        var plan = ParsePlan(await llm.Ask("Break the request into 2-5 independent writing subtasks. "
            + "Reply with only a JSON array of strings.", request, Tier.Smart));
        log("plan", $"{plan.Count} subtasks");
        var parts = await Task.WhenAll(plan.Select(task =>
            llm.Ask($"You are a technical writer. Do only this subtask: {task}", request, Tier.Fast)));
        for (var i = 0; i < parts.Length; i++) log($"worker {i + 1}", parts[i]);
        var final = await llm.Ask("Combine these sections into one release-notes document. Keep it tight.",
            string.Join("\n\n---\n\n", parts), Tier.Smart);
        log("combined", final);
        return final;
    }

    public const string Judge = "You review support replies. Criteria: apologises, states the refund amount, and says when the money "
        + "arrives (5-7 business days). This workflow calls no tools, so fail any reply that says a refund or other "
        + "action already happened. Reply PASS, or FAIL: <what to fix>.";

    public static async Task<(string Draft, bool Passed)> EvaluateOptimize(ILlm llm, string ticket, Log log, int maxRounds = 3)
    {
        var (prompt, draft) = (ticket, "");
        for (var round = 1; round <= maxRounds; round++)
        {
            draft = await llm.Ask("Write a short, empathetic support reply. Output only the reply.", prompt, Tier.Smart);
            log($"draft {round}", draft);
            var verdict = (await llm.Ask(Judge, draft, Tier.Fast)).Trim();
            log($"judge {round}", verdict);
            if (verdict.ToUpperInvariant().StartsWith("PASS")) return (draft, true);
            prompt = $"Customer: {ticket}\nYour previous draft: {draft}\nFeedback: {verdict}\nRewrite the reply.";
        }
        log("cap", $"no PASS after {maxRounds} rounds -> a person reviews it");
        return (draft, false);
    }
}
