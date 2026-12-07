namespace LadleLoom.Upgrades;

public sealed class Search : ISearchBuild
{
    public const string NotBuilt = "Upgrade 1 (search) is not built yet. guide/upgrade-1-search.md says how; " +
                                   "DESK_BUILD=reference runs the finished one.";

    public List<int> VectorRanking(double[] question, IReadOnlyList<double[]> sections) =>
        throw new NotImplementedException(NotBuilt);

    public List<int> Fuse(IReadOnlyList<List<int>> rankings) => throw new NotImplementedException(NotBuilt);

    public List<int> RerankByKeyWords(HashSet<string> wanted, IReadOnlyList<(int Doc, HashSet<string> Words)> candidates) =>
        throw new NotImplementedException(NotBuilt);

    public string RerankPrompt(string question, IReadOnlyList<(string Heading, string Text)> passages) =>
        throw new NotImplementedException(NotBuilt);

    public int Pick(string reply, int count) => throw new NotImplementedException(NotBuilt);
}
