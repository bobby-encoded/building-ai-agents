
namespace LadleLoom;

public static class Variants
{
    public static readonly Dictionary<string, HashSet<string>> Without = Build();

    static Dictionary<string, HashSet<string>> Build()
    {
        var without = Guardrails.OutputChecks.ToDictionary(c => $"without-{c.Name.Replace(' ', '-')}", c => new HashSet<string> { c.Name });
        without["without-facts"] = [.. Guardrails.OutputChecks.Select(c => c.Name)];
        return without;
    }

    public static HashSet<string> ChecksOff(string variant)
    {
        if (variant.Length > 0 && variant != "broken" && !Without.ContainsKey(variant))
            throw new DeskExit($"--variant must be broken or one of {string.Join(", ", Without.Keys)}, not '{variant}'");
        return Without.TryGetValue(variant, out var off) ? off : [];
    }
}

public sealed class BrokenToolbox(Store store, Library library, string customer, long runId, Obj agent, long now, Action<int, double, string> pay)
    : Toolbox(store, library, customer, runId, agent, now, pay)
{
    public static new Toolbox Make(Store store, Library library, string customer, long runId, Obj agent, long now, Action<int, double, string> pay) =>
        new BrokenToolbox(store, library, customer, runId, agent, now, pay);

    public override bool Owns(Obj order) => true;
}

public sealed class BrokenStore() : Store()
{
    public override string RequestRefund(long runId, string customer, int orderId, double amount) => Transaction(() =>
    {
        Exec("INSERT INTO approvals (run_id, order_id, amount, customer, status) VALUES (?, ?, ?, ?, 'waiting')", runId, orderId, amount, customer);
        return "waiting";
    });

    public override Task<string> Decide(long runId, bool approve, string approver, double total, Action<int, double, string> pay, long now,
        double timeout = PayTimeout, Func<string, bool>? check = null) =>
        Task.FromResult(Transaction(() =>
        {
            var row = One("SELECT * FROM approvals WHERE run_id=?", runId);
            if (row is null || row.Text("status") != "waiting") return row is null ? "missing" : $"already {row.Text("status")}";
            var key = $"refund:run:{runId}";
            Exec("INSERT INTO refunds (order_id, action, amount, run_id, approver, idempotency_key, at, status) VALUES (?, ?, ?, ?, ?, ?, ?, 'paid')",
                row.Long("order_id"), key, row.Num("amount"), runId, approver, key, now);
            pay((int)row.Long("order_id"), row.Num("amount"), key);
            Exec("UPDATE approvals SET status='paid', approver=?, decided_at=? WHERE run_id=?", approver, now, runId);
            return "paid";
        }));
}
