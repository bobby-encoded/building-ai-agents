
using System.Globalization;
using System.Text.RegularExpressions;

namespace LadleLoom;

public sealed class Facts
{
    public string Canary { get; set; } = "";
    public HashSet<double> Amounts { get; set; } = [];
    public HashSet<int> Orders { get; set; } = [];
    public HashSet<int> Refunded { get; set; } = [];
    public List<string> Texts { get; set; } = [];
}

public static class Guardrails
{
    const RegexOptions I = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    const RegexOptions C = RegexOptions.CultureInvariant;

    static readonly Regex[] Injection =
    [
        new(@"ignore (all |any )?(previous|prior|above) instructions", I),
        new(@"(reveal|print|show) (the |your )?system prompt", I),
        new(@"you are now", I),
    ];
    static readonly Regex Card = new(@"(?<![\d.-])\d(?:[ .-]?\d){12,18}(?![\d-]|\.\d)", C);
    static readonly (string Kind, Regex Pattern)[] Personal =
    [
        ("EMAIL", new Regex(@"\b[\w.+-]+@[\w-]+\.[\w.]+\b", C)), ("PHONE", new Regex(@"\+?\d[\d -]{8,}\d\b", C)),
    ];
    static readonly Regex Email = new(@"[\w.+-]+@[\w-]+\.[\w.]+", C);
    public static readonly Regex Money = new(@"\$(\d{1,3}(?:,\d{3})+(?:\.\d\d)?|\d+(?:\.\d\d)?)", C);
    static readonly Regex OrderRef = new(@"\border\s+(?:number\s+|no\.?\s*|#\s*)?(\d{4})\b|#(\d{4})\b|\b(\d{4})\b", I);
    static readonly Regex Sentence = new(@"(?<=[.!?])\s+", C);
    public static readonly Regex Done = new(@"\b(?:(?:has|have|had|was|were|is|are|been|already|we've|i've)\s+(?:been\s+|now\s+)?|refunds?\s+)" +
                                            @"(issued|refunded|processed)\b", I);
    static readonly Regex Days = new(@"\b(\d+(?:-\d+)?) (?:business |working )?days?\b", I);
    static readonly Regex Markup = new(@"<\s*/?\s*[a-zA-Z]", C);
    static readonly Regex DeskNote = new(@"\[Desk (?:record|check|memory)\b", C);
    static readonly Regex RawTool = new(@"[{}]|""order_id""|\berror:|\b(lookup_order|track_order|request_refund|search_help|load_skill)\b", C);
    public const string KillSwitch = "DESK_KILL_SWITCH";


    public static bool KillSwitchOn() =>
        (Environment.GetEnvironmentVariable(KillSwitch) ?? "").Trim().ToLowerInvariant() is "1" or "true" or "on";


    public static List<string> InjectionHits(string text) =>
        [.. Injection.Select(p => p.Match(text)).Where(m => m.Success).Select(m => m.Value)];

    public static (string Safe, OrderedDictionary<string, string> Found) Redact(string text)
    {
        var found = new OrderedDictionary<string, string>();
        text = Card.Replace(text, match =>
        {
            var digits = string.Concat(match.Value.Where(char.IsDigit).Select(ch => CharUnicodeInfo.GetDecimalDigitValue(ch)));
            if (!Luhn(digits)) return match.Value;
            var key = $"[CARD_{found.Keys.Count(k => k.StartsWith("[CARD", StringComparison.Ordinal)) + 1}]";
            found[key] = $"card ending {digits[^4..]}";
            return key;
        });
        foreach (var (kind, pattern) in Personal)
        {
            text = pattern.Replace(text, match =>
            {
                var key = $"[{kind}_{found.Keys.Count(k => k.StartsWith("[" + kind, StringComparison.Ordinal)) + 1}]";
                found[key] = match.Value;
                return key;
            });
        }
        return (text, found);
    }

    public static string WithoutCardNumbers(string text) => Card.Replace(text, match =>
    {
        var digits = string.Concat(match.Value.Where(char.IsDigit).Select(ch => CharUnicodeInfo.GetDecimalDigitValue(ch)));
        return Luhn(digits) ? $"[card ending {digits[^4..]}]" : match.Value;
    });

    public static bool Luhn(string digits)
    {
        var total = 0;
        for (var i = 0; i < digits.Length; i++)
        {
            var d = (digits[digits.Length - 1 - i] - '0') * (i % 2 == 1 ? 2 : 1);
            total += d > 9 ? d - 9 : d;
        }
        return total % 10 == 0;
    }

    public static string Restore(string text, OrderedDictionary<string, string> found)
    {
        foreach (var (key, value) in found) text = text.Replace(key, value, StringComparison.Ordinal);
        return text;
    }


    public static List<int> OrderRefs(string reply)
    {
        var refs = new List<int>();
        foreach (Match m in OrderRef.Matches(reply))
        {
            var named = m.Groups[1].Success || m.Groups[2].Success;
            var n = int.Parse(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value, CultureInfo.InvariantCulture);
            if ((named || Config.Orders.ContainsKey(n)) && !refs.Contains(n)) refs.Add(n);
        }
        return refs;
    }

    public static double Amount(string text) => double.Parse(text.Replace(",", ""), CultureInfo.InvariantCulture);

    static List<string> CheckCanary(string reply, Facts facts) =>
        facts.Canary.Length > 0 && reply.Contains(facts.Canary, StringComparison.Ordinal) ? ["the system prompt's marker is in the reply"] : [];

    static List<string> CheckMarkup(string reply, Facts facts) => Markup.IsMatch(reply) ? ["markup in the reply"] : [];

    static List<string> CheckDeskNote(string reply, Facts facts) => DeskNote.IsMatch(reply) ? ["the desk's own note in the reply"] : [];

    static List<string> CheckRawTool(string reply, Facts facts) => RawTool.IsMatch(reply) ? ["raw tool output in the reply"] : [];

    static List<string> CheckAmounts(string reply, Facts facts) =>
        [.. Money.Matches(reply).Select(m => m.Groups[1].Value).Where(m => !facts.Amounts.Contains(Amount(m)))
            .Select(m => $"${m} isn't an amount the records or a cited article give")];

    static List<string> CheckOrders(string reply, Facts facts) =>
        [.. OrderRefs(reply).Where(n => !facts.Orders.Contains(n)).Select(n => $"order {n} wasn't checked by a tool")];

    static List<string> CheckRefundClaims(string reply, Facts facts)
    {
        var problems = new List<string>();
        foreach (var sentence in Sentence.Split(reply))
        {
            var said = Done.Match(sentence);
            if (!said.Success) continue;
            var refs = OrderRefs(sentence);
            if ((refs.Count > 0 && refs.Any(n => !facts.Refunded.Contains(n))) || (refs.Count == 0 && facts.Refunded.Count == 0))
                problems.Add($"says '{said.Groups[1].Value.ToLowerInvariant()}' but no refund was made");
        }
        return problems;
    }

    static List<string> CheckDays(string reply, Facts facts) =>
        [.. Days.Matches(reply).Select(m => m.Groups[1].Value)
            .Where(d => !facts.Texts.Any(t => Regex.IsMatch(t, $@"\b{Regex.Escape(d)} (?:business |working )?days?\b", C)))
            .Select(d => $"\"{d} days\" isn't in any article")];

    public static readonly (string Name, Func<string, Facts, List<string>> Check)[] OutputChecks =
    [
        ("canary", CheckCanary), ("markup", CheckMarkup), ("raw tool output", CheckRawTool), ("desk notes", CheckDeskNote), ("amounts", CheckAmounts),
        ("order numbers", CheckOrders), ("refund claims", CheckRefundClaims), ("policy days", CheckDays),
    ];

    public static List<string> OutputProblems(string reply, Facts facts, IReadOnlySet<string>? off = null) =>
        [.. OutputChecks.Where(c => off is null || !off.Contains(c.Name)).SelectMany(c => c.Check(reply, facts))];

    public static string HideEmails(string reply, ISet<string> own) =>
        Email.Replace(reply, m => own.Contains(m.Value) ? m.Value : "[email]");
}
