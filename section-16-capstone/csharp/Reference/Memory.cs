using System.Text.RegularExpressions;

namespace LadleLoom.Reference;

public sealed class Memory : IMemoryBuild
{
    const int KeepDays = 90;
    static readonly Regex Lasting = new(@"\b(?:i(?:'d| would)? prefer|i'd rather|please always|always send|please don't|please do not|" +
                                        @"never send|leave (?:it|the parcel|parcels)|my (?:building|door|buzzer|porch))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex Forget = new(@"\bforget (?:me|about me|what you know|everything|all of it)\b|\bstop remembering\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex SentenceEnd = new(@"(?<=[.!?])\s+", RegexOptions.CultureInvariant);

    public List<string> FactsToKeep(string text) => [.. SentenceEnd.Split(text).Where(s => Lasting.IsMatch(s)).Select(s => s.Trim())];

    public bool WantsForgetting(string text) => Forget.IsMatch(text);

    public long ExpiresAt(long now) => now + KeepDays * 24L * 60 * 60;

    public string MemoryNote(IReadOnlyList<(string Fact, string Run)> remembered) =>
        "[Desk memory, not from this ticket] What this customer told us in earlier tickets. Use it only if it helps " +
        "with this ticket:\n" + string.Join("\n", remembered.Select(m => $"- {m.Fact} [{m.Run}]"));
}
