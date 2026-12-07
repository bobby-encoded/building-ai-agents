namespace LadleLoom.Upgrades;

public sealed class Memory : IMemoryBuild
{
    public const string NotBuilt = "Upgrade 3 (memory) is not built yet. guide/upgrade-3-memory.md says how; " +
                                   "DESK_BUILD=reference runs the finished one.";

    public List<string> FactsToKeep(string text) => throw new NotImplementedException(NotBuilt);

    public bool WantsForgetting(string text) => throw new NotImplementedException(NotBuilt);

    public long ExpiresAt(long now) => throw new NotImplementedException(NotBuilt);

    public string MemoryNote(IReadOnlyList<(string Fact, string Run)> remembered) => throw new NotImplementedException(NotBuilt);
}
