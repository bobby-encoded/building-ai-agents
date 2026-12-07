namespace LadleLoom.Upgrades;

public sealed class Specialist : ISpecialistBuild
{
    public const string NotBuilt = "Upgrade 4 (the specialist) is not built yet. guide/upgrade-4-mcp.md says how; " +
                                   "DESK_BUILD=reference runs the finished one.";

    public string Pick(IReadOnlyList<string> conversation) => throw new NotImplementedException(NotBuilt);

    public List<string> ToolsFor(string agent, IReadOnlyList<string> tools) => throw new NotImplementedException(NotBuilt);

    public string PromptFor(string agent, string basePrompt) => throw new NotImplementedException(NotBuilt);
}
