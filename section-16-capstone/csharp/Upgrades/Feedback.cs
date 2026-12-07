namespace LadleLoom.Upgrades;

public sealed class Feedback : IFeedbackBuild
{
    public const string NotBuilt = "Upgrade 3 (the feedback loop) is not built yet. guide/upgrade-3-memory.md says how; " +
                                   "DESK_BUILD=reference runs the finished one.";

    public (List<Obj> New, List<Obj> Waiting) Promote(IReadOnlyList<Obj> checks, IReadOnlyList<Obj> cases) =>
        throw new NotImplementedException(NotBuilt);
}
