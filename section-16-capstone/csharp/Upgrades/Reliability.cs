namespace LadleLoom.Upgrades;

public sealed class Reliability : IReliabilityBuild
{
    public const string NotBuilt = "Upgrade 2 (reliability) is not built yet. guide/upgrade-2-reliability.md says how; " +
                                   "DESK_BUILD=reference runs the finished one.";

    public string? Progress(Obj ev) => throw new NotImplementedException(NotBuilt);

    public string Sse(string ev, Obj data) => throw new NotImplementedException(NotBuilt);

    public List<string> Sentences(string reply) => throw new NotImplementedException(NotBuilt);

    public ICircuitBreaker CircuitBreaker(int threshold = 3, double cooldown = 30.0, Func<double>? clock = null) =>
        throw new NotImplementedException(NotBuilt);

    public IModel Fallback(IModel primary, IModel? backup, ICircuitBreaker breaker) => throw new NotImplementedException(NotBuilt);
}
