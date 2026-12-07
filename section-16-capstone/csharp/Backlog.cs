
namespace LadleLoom;

public static class Backlog
{
    static readonly string Db = Path.Combine(Directory.GetCurrentDirectory(), "backlog.sqlite3");

    public static void FillQueue(Desk desk, List<Obj> tickets)
    {
        var store = desk.Store;
        store.Transaction(() =>
        {
            store.Exec("CREATE TABLE IF NOT EXISTS queue (n INTEGER PRIMARY KEY, customer TEXT, ticket TEXT, run_id INTEGER)");
            if (store.One("SELECT 1 FROM queue") is null)
                foreach (var (t, i) in tickets.Select((t, i) => (t, i + 1)))
                    store.Exec("INSERT INTO queue (n, customer, ticket) VALUES (?, ?, ?)", i, t.Text("customer"), t.Text("ticket"));
        });
    }

    public static Task<Run> Answer(Desk desk, IdentityProvider idp, long n, string customer, string ticket, long expires) =>
        desk.TicketAsync(idp.Issue(customer, Identity.CustomerScopes, expires), ticket,
            onSaved: run => desk.Store.Exec("UPDATE queue SET run_id=? WHERE n=?", run.Id, n));

    public static async Task<int> Run(string[] args)
    {
        var at = Array.IndexOf(args, "--crash-after");
        var crashAfter = at >= 0 ? int.Parse(args[at + 1]) : 0;
        var (desk, idp) = Wiring.OpenDesk(Db);
        if (idp is null)
            throw new DeskExit("--backlog signs the queued customers' test tokens itself, so leave DESK_IDP_PUBLIC_KEY unset " +
                               "for it. A real queue keeps the identity each ticket arrived with.");
        var store = desk.Store;
        FillQueue(desk, Config.ReadJsonl("backlog.jsonl"));
        var pending = store.Query("SELECT n, customer, ticket FROM queue WHERE run_id IS NULL ORDER BY n");
        var total = Convert.ToInt64(store.Scalar("SELECT COUNT(*) FROM queue"));
        Console.WriteLine($"Overnight backlog · {desk.Models.Label}\n  {total - pending.Count} of {total} done before this start\n");
        var expires = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 15 * 60;
        var count = 0;
        foreach (var row in pending)
        {
            count++;
            var (n, customer, ticket) = (row.Long("n"), row.Text("customer"), row.Text("ticket"));
            var run = await Answer(desk, idp, n, customer, ticket, expires);
            Console.WriteLine($"  {n,2}  {run.Name}  {customer,-5} {run.Status,-17} {(run.Reply.Length > 70 ? run.Reply[..70] : run.Reply)}");
            if (crashAfter > 0 && count == crashAfter)
            {
                Console.WriteLine($"\n  (stopped after {crashAfter}, as if the process died: run it again to carry on)");
                return 0;
            }
        }
        var waiting = store.Waiting();
        Console.WriteLine($"\n  {total} of {total} done · waiting for a person in the morning: " +
                          (waiting.Count > 0
                              ? string.Join(", ", waiting.Select(w => $"{Store.RunName(w.Long("run_id"))} (order {w.Long("order_id")}, ${Fmt.Fixed(w.Num("amount"), 2)})"))
                              : "nothing"));
        Console.WriteLine($"  audit log: {store.AuditRows().Count} entries, {(desk.Audit.Verify() == 0 ? "intact" : "broken")}");
        store.Dispose();
        foreach (var extra in new[] { "", "-wal", "-shm" }) File.Delete(Db + extra);
        return 0;
    }
}
