namespace LadleLoom;

public interface ISearchBuild
{
    List<int> VectorRanking(double[] question, IReadOnlyList<double[]> sections);
    List<int> Fuse(IReadOnlyList<List<int>> rankings);
    List<int> RerankByKeyWords(HashSet<string> wanted, IReadOnlyList<(int Doc, HashSet<string> Words)> candidates);
    string RerankPrompt(string question, IReadOnlyList<(string Heading, string Text)> passages);
    int Pick(string reply, int count);
}

public interface ICircuitBreaker
{
    string State { get; }
    int Failures { get; }
    bool Allow();
    void Succeeded();
    void Failed();
}

public interface IReliabilityBuild
{
    string? Progress(Obj ev);
    string Sse(string ev, Obj data);
    List<string> Sentences(string reply);
    ICircuitBreaker CircuitBreaker(int threshold = 3, double cooldown = 30.0, Func<double>? clock = null);
    IModel Fallback(IModel primary, IModel? backup, ICircuitBreaker breaker);
}

public interface IMemoryBuild
{
    List<string> FactsToKeep(string text);
    bool WantsForgetting(string text);
    long ExpiresAt(long now);
    string MemoryNote(IReadOnlyList<(string Fact, string Run)> remembered);
}

public interface IFeedbackBuild
{
    (List<Obj> New, List<Obj> Waiting) Promote(IReadOnlyList<Obj> checks, IReadOnlyList<Obj> cases);
}

public sealed class McpSession
{
    public string Customer { get; set; } = "";
    public long RunId { get; set; }
    public Toolbox? Toolbox { get; set; }
}

public interface IMcpToolsBuild
{
    Obj Annotations(string tool);
    Task<(string Text, bool IsError)> Call(Desk desk, McpSession session, string token, string tool, Obj args, long now);
}

public interface ISpecialistBuild
{
    string Pick(IReadOnlyList<string> conversation);
    List<string> ToolsFor(string agent, IReadOnlyList<string> tools);
    string PromptFor(string agent, string basePrompt);
}

public interface IPostgresBuild
{
    string Schema();
    string Placeholders(string sql);
    string LockSql();
}

public static class Builds
{
    public static IPostgresBuild Postgres() => Reference ? new LadleLoom.Reference.Postgres() : new LadleLoom.Upgrades.Postgres();

    public static IMcpToolsBuild McpTools() => Reference ? new LadleLoom.Reference.McpTools() : new LadleLoom.Upgrades.McpTools();

    public static ISpecialistBuild Specialist() => Reference ? new LadleLoom.Reference.Specialist() : new LadleLoom.Upgrades.Specialist();

    public static IMemoryBuild Memory() => Reference ? new LadleLoom.Reference.Memory() : new LadleLoom.Upgrades.Memory();

    public static IFeedbackBuild Feedback() => Reference ? new LadleLoom.Reference.Feedback() : new LadleLoom.Upgrades.Feedback();

    public static bool Reference => Environment.GetEnvironmentVariable("DESK_BUILD") == "reference";

    public static IReliabilityBuild Reliability() =>
        Reference ? new LadleLoom.Reference.Reliability() : new LadleLoom.Upgrades.Reliability();

    public static ISearchBuild Search() => Reference ? new LadleLoom.Reference.Search() : new LadleLoom.Upgrades.Search();
}
