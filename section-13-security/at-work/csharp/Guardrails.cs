
using System.Text.RegularExpressions;

namespace AgentHarness;

public static class Guardrails
{
    static readonly string[] OnTopic = ["order", "refund", "deliver", "arrived", "cracked", "broken", "damaged", "return",
        "track", "parcel", "ship", "late", "where", "linen", "wash", "charged"];
    static readonly (string Kind, string Pattern)[] Patterns =
        [("CARD", @"\b(?:\d[ -]?){12,15}\d\b"), ("EMAIL", @"\b[\w.+-]+@[\w-]+\.[\w.]+\b"), ("PHONE", @"\+?\d[\d -]{8,}\d\b")];
    public static readonly (string Tool, string Level)[] Risk =
        [("lookup_order", "low"), ("track_order", "low"), ("run_python", "medium"), ("refund", "high")];
    public static readonly Dictionary<string, string> WhatRiskMeans =
        new() { ["low"] = "allow", ["medium"] = "allow, in the sandbox", ["high"] = "a person approves" };
    public const string OffTopicReply = "I can help with orders, deliveries, refunds and caring for our products. For anything else, please email the team.";

    public static bool Relevant(string text) => OnTopic.Any(text.ToLowerInvariant().Contains);

    public static (string Safe, List<(string Key, string Value)> Found) Redact(string text)
    {
        var found = new List<(string Key, string Value)>();
        foreach (var (kind, pattern) in Patterns)
            text = Regex.Replace(text, pattern, m =>
            {
                var key = $"[{kind}_{found.Count(f => f.Key.StartsWith("[" + kind)) + 1}]";
                var digits = Regex.Replace(m.Value, @"\D", "");
                found.Add((key, kind == "CARD" ? $"card ending {digits[^4..]}" : m.Value));
                return key;
            });
        return (text, found);
    }

    public static string Restore(string text, List<(string Key, string Value)> found)
    {
        foreach (var (key, value) in found) text = text.Replace(key, value);
        return text;
    }

    public static (string Saw, Outcome? Out) Guarded(string ticket, IModel model, string customer = "maya")
    {
        if (!Relevant(ticket)) return ("(nothing: stopped before the model)", null);
        var (safe, _) = Redact(ticket);
        return (safe, Loops.Harness(safe, [], model, customer));
    }
}
