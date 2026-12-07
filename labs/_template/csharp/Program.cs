
using System.Globalization;
using Labs;

const int Repeats = 3;
const string PricedAs = "claude-haiku-5-5";

Console.OutputEncoding = System.Text.Encoding.UTF8;
var kind = Kit.Mode(args);
Console.WriteLine(Kit.ModeLine(kind));
var problem = Kit.Check(kind);
if (problem != "") { Console.WriteLine($"✗ {problem}"); return 1; }
Console.WriteLine("Hello lab · section 5's golden set, graded by section 5's graders\n");
var table = Kit.Table(["model", "cases", "repeats", "passed", "90% interval", "tokens", "est. cost"], [await Experiment(kind)]);
Console.WriteLine(string.Join("\n", table));
Console.WriteLine($"\n  est. cost: what {PricedAs} would charge for these tokens (section 9's price table), not a bill.");
return 0;

static async Task<List<object>> Experiment(string kind)
{
    var cases = Kit.Golden();
    var runs = await Kit.Repeat(kind, Repeats);
    var (counts, total) = (runs.Select(r => r.Passed).ToList(), cases.Count);
    var (low, high) = Kit.Bootstrap(runs[0].Cases.Select(c => runs.Count(r => r.Cases.First(x => x.Id == c.Id).Passed)).ToList(), Repeats);
    var model = Kit.Model(kind);
    var answers = new List<Answer>();
    foreach (var c in cases) answers.Add(await model.Ask(Evals.Sut.TriagePrompt["v1"], c.GetProperty("input").GetString()!));
    int tokensIn = answers.Sum(a => a.InputTokens), tokensOut = answers.Sum(a => a.OutputTokens);
    return [model.Name, total, Repeats, $"{counts.Min()}/{total} to {counts.Max()}/{total}", $"{low}% to {high}%",
            tokensIn + tokensOut, "$" + Kit.Cost(PricedAs, tokensIn, tokensOut).ToString("0.000000", CultureInfo.InvariantCulture)];
}
