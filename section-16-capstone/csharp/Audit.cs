
using System.Security.Cryptography;
using System.Text;

namespace LadleLoom;

public sealed class AuditLog(Store store, string? key = null)
{
    public const string DevKey = "dev-audit-key-not-secret";

    readonly byte[] key = Encoding.UTF8.GetBytes(key is { Length: > 0 } ? key
        : Environment.GetEnvironmentVariable("DESK_AUDIT_KEY") is { Length: > 0 } set ? set : DevKey);

    public static string Canonical(long seq, long at, string actor, string customer, long runId, object? ev) =>
        Json.Dumps(new Obj { ["seq"] = seq, ["at"] = at, ["actor"] = actor, ["customer"] = customer, ["run_id"] = runId, ["event"] = ev },
            sortKeys: true);

    string Mac(string previous, string row) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(previous + row)));

    public (long First, long Last) Append(string actor, string customer, long runId, IEnumerable<Obj> events, long now) =>
        store.Transaction(() =>
        {
            var last = store.One("SELECT seq, mac FROM audit ORDER BY seq DESC LIMIT 1");
            var (seq, previous) = last is null ? (0L, "start") : (last.Long("seq"), last.Text("mac"));
            var first = seq + 1;
            foreach (var ev in events)
            {
                seq++;
                previous = Mac(previous, Canonical(seq, now, actor, customer, runId, ev));
                store.Exec("INSERT INTO audit (seq, at, actor, customer, run_id, event, mac) VALUES (?, ?, ?, ?, ?, ?, ?)",
                    seq, now, actor, customer, runId, Json.Dumps(ev, sortKeys: true), previous);
            }
            return (first, seq);
        });

    public long Verify()
    {
        var (previous, expected) = ("start", 1L);
        foreach (var row in store.AuditRows())
        {
            var ev = Json.Parse(row.Text("event"));
            var mac = Mac(previous, Canonical(row.Long("seq"), row.Long("at"), row.Text("actor"), row.Text("customer"), row.Long("run_id"), ev));
            if (row.Long("seq") != expected
                || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(mac), Encoding.ASCII.GetBytes(row.Text("mac"))))
                return row.Long("seq");
            (previous, expected) = (row.Text("mac"), expected + 1);
        }
        return 0;
    }

    public List<Obj> Events() => [.. store.AuditRows().Select(r =>
    {
        var o = new Obj { ["seq"] = r.Long("seq"), ["actor"] = r.Text("actor"), ["customer"] = r.Text("customer"), ["run_id"] = r.Long("run_id") };
        foreach (var (k, v) in (Obj)Json.Parse(r.Text("event"))!) o[k] = v;
        return o;
    })];
}
