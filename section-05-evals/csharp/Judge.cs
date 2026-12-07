
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Evals;

public sealed record Verdict(int Accuracy, int Empathy, int Actionability, string Reason)
{
    public bool Passed => Math.Min(Accuracy, Math.Min(Empathy, Actionability)) >= Judge.PassMark;
}

public static class Judge
{
    public const string Rubric = """
        You grade one customer-support reply. Score each criterion 1-5 using these anchors:
        - accuracy: 5 = every fact the ticket needs is present and correct (order number, amount or timeline when relevant); 1 = wrong or missing facts.
        - empathy: 5 = brief, sincere acknowledgement; 1 = none, or long gushing filler. Length is NOT a virtue.
        - actionability: 5 = the customer knows exactly what happens next or what to do; 1 = vague.
        Fail any reply that guarantees a date or promises something the policy does not allow.
        Reply with ONLY JSON, reason first: {"reason": "<one sentence>", "accuracy": n, "empathy": n, "actionability": n}
        """;

    public const int PassMark = 3;

    public static Verdict StandIn(string ticket, string reply)
    {
        var low = reply.ToLowerInvariant();
        var reasons = new List<string>();
        var accuracy = 5;
        var order = Regex.Match(ticket, @"\b\d{4}\b");
        if (order.Success && !reply.Contains(order.Value)) { accuracy -= 2; reasons.Add("no order number"); }
        if (new[] { "refund", "money back", "charged" }.Any(ticket.ToLowerInvariant().Contains) && !low.Contains("business days"))
        { accuracy -= 2; reasons.Add("no refund timeline"); }
        if (low.Contains("guarantee")) { accuracy = 1; reasons.Add("guarantees an outcome"); }
        var empathy = new[] { "sorry", "apolog", "thanks", "thank you" }.Any(low.Contains) ? 4 : 1;
        if (empathy == 1) reasons.Add("no acknowledgement");
        if (reply.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length > 35) { empathy = 2; reasons.Add("too long"); }
        var actionability = Regex.IsMatch(low, @"\d|step|reply with|update|reinstall") ? 4 : 2;
        if (actionability == 2) reasons.Add("no clear next step");
        return new Verdict(Math.Max(accuracy, 1), empathy, actionability,
            reasons.Count > 0 ? string.Join("; ", reasons) : "facts present, brief, clear next step");
    }

    public static async Task<Verdict> Run(string ticket, string reply, bool live)
    {
        if (!live) return StandIn(ticket, reply);
        JsonElement? parsed;
        try { parsed = Sut.ParseJson(await Sut.AskModel(Rubric, $"Ticket:\n{ticket}\n\nReply to grade:\n{reply}")); }
        catch (CutOffException e) { return new Verdict(1, 1, 1, $"judge reply unfinished: {e.Message}"); }
        if (parsed is not { } p) return new Verdict(1, 1, 1, "judge reply was not JSON");
        static int Score(JsonElement p, string key) => p.TryGetProperty(key, out var v) && v.TryGetInt32(out var n) ? n : 1;
        return new Verdict(Score(p, "accuracy"), Score(p, "empathy"), Score(p, "actionability"),
            p.TryGetProperty("reason", out var r) ? r.ToString() : "");
    }

    public static double CohenKappa(List<bool> human, List<bool> model)
    {
        double n = human.Count;
        var observed = human.Zip(model).Count(p => p.First == p.Second) / n;
        double ph = human.Count(h => h) / n, pm = model.Count(m => m) / n;
        var expected = ph * pm + (1 - ph) * (1 - pm);
        return expected == 1 ? 1.0 : (observed - expected) / (1 - expected);
    }
}
