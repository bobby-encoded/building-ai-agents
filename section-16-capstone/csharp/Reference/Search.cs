using System.Text.RegularExpressions;

namespace LadleLoom.Reference;

public sealed class Search : ISearchBuild
{
    const double RrfK = 60;
    static readonly Regex Number = new(@"\d+", RegexOptions.CultureInvariant);

    public List<int> VectorRanking(double[] question, IReadOnlyList<double[]> sections)
    {
        var scores = sections.Select(row => row.Zip(question, (a, b) => a * b).Sum()).ToList();
        return [.. Enumerable.Range(0, sections.Count).OrderBy(i => -scores[i]).ThenBy(i => i)];
    }

    public List<int> Fuse(IReadOnlyList<List<int>> rankings)
    {
        var fused = new Dictionary<int, double>();
        foreach (var ranking in rankings)
            for (var position = 1; position <= ranking.Count; position++)
                fused[ranking[position - 1]] = fused.GetValueOrDefault(ranking[position - 1]) + 1.0 / (RrfK + position);
        return [.. fused.Keys.OrderBy(d => -fused[d]).ThenBy(d => d)];
    }

    public List<int> RerankByKeyWords(HashSet<string> wanted, IReadOnlyList<(int Doc, HashSet<string> Words)> candidates) =>
        [.. candidates.OrderBy(c => -c.Words.Count(wanted.Contains)).Select(c => c.Doc)];

    public string RerankPrompt(string question, IReadOnlyList<(string Heading, string Text)> passages)
    {
        var listed = string.Join("\n", passages.Select((p, i) => $"<passage number=\"{i + 1}\">\n{p.Heading}: {p.Text}\n</passage>"));
        return $"A customer asked: {question}\n\n{listed}\n\nWhich passage answers the question best? Reply with its number only.";
    }

    public int Pick(string reply, int count)
    {
        var found = Number.Match(reply);
        var n = found.Success && int.TryParse(found.Value, out var parsed) ? parsed - 1 : -1;
        return n >= 0 && n < count ? n : 0;
    }
}
