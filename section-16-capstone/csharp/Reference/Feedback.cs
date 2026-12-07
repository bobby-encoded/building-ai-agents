namespace LadleLoom.Reference;

public sealed class Feedback : IFeedbackBuild
{
    public (List<Obj> New, List<Obj> Waiting) Promote(IReadOnlyList<Obj> checks, IReadOnlyList<Obj> cases)
    {
        var known = cases.Select(c => c.Text("ticket")).ToHashSet();
        var (fresh, waiting) = (new List<Obj>(), new List<Obj>());
        foreach (var check in checks)
        {
            if (check.Flag("ok")) continue;
            if (!check.ContainsKey("expect"))
            {
                waiting.Add(check);
                continue;
            }
            var (ticket, _) = Guardrails.Redact(check.Text("ticket"));
            if (!known.Add(ticket)) continue;
            fresh.Add(new Obj
            {
                ["id"] = $"live-{check.Text("run")}", ["customer"] = check.Text("customer"), ["ticket"] = ticket,
                ["expect"] = check.Get("expect"), ["source"] = $"spot check, day {check.Get("day")}: {check.Text("note")}",
            });
        }
        return (fresh, waiting);
    }
}
