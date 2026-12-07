
namespace AgentLoop;

public sealed record Price(double Input, double CacheWrite, double CacheRead, double Output);

public static class Cost
{
    public static readonly Dictionary<string, Price> Prices = new()
    {
        ["claude-sonnet-5-5"] = new(2.00, 2.50, 0.10, 10.00),
        ["claude-haiku-5-5"] = new(0.10, 0.125, 0.01, 0.50),
        ["claude-opus-5-5"] = new(4.00, 5.00, 0.20, 20.00),
    };
    public const string PricedAs = "claude-sonnet-5-5";
    public const int MinCacheable = 512;
    public const int HandbookTokens = 3_000;

    public static double Usd(Usage u, string model = PricedAs)
    {
        var p = Prices.GetValueOrDefault(model, Prices[PricedAs]);
        return (u.InputTokens * p.Input + u.CacheWrite * p.CacheWrite + u.CacheRead * p.CacheRead
                + u.OutputTokens * p.Output) / 1_000_000;
    }

    public static List<Usage> WithCache(List<Usage> calls)
    {
        var priced = new List<Usage>();
        var cached = 0;
        foreach (var call in calls)
        {
            if (call.Prompt < MinCacheable)
            {
                priced.Add(new Usage(call.Prompt, call.OutputTokens));
                continue;
            }
            priced.Add(new Usage(0, call.OutputTokens, CacheRead: cached, CacheWrite: call.Prompt - cached));
            cached = call.Prompt;
        }
        return priced;
    }

    public static List<Usage> PlusHandbook(List<Usage> calls) =>
        calls.Select(c => new Usage(c.Prompt + HandbookTokens, c.OutputTokens)).ToList();

    public static (double Before, double After) CachingTable(List<Usage> calls, Action<string>? say = null)
    {
        say ??= Console.WriteLine;
        say($"  {"call",-6}{"prompt tokens",14}{"no cache",12}{"cached",12}");
        var cached = WithCache(calls);
        for (var n = 0; n < calls.Count; n++)
            say($"  {n + 1,-6}{calls[n].Prompt.ToString("N0"),14}{"$" + Usd(calls[n]).ToString("F5"),12}{"$" + Usd(cached[n]).ToString("F5"),12}");
        var (before, after) = (calls.Sum(c => Usd(c)), cached.Sum(c => Usd(c)));
        say($"  {"ticket",-6}{"",14}{"$" + before.ToString("F5"),12}{"$" + after.ToString("F5"),12}");
        return (before, after);
    }
}
