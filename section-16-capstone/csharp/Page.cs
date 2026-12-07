namespace LadleLoom;

public static class Page
{
    const int Newest = 30;
    const string EditedMark = " (edited)";

    public static string File => Path.GetFullPath(Path.Combine(Config.Data, "..", "page", "index.html"));

    public static Obj Report(Desk desk)
    {
        var rows = desk.Store.AllRuns();
        rows.Reverse();
        var broken = desk.Audit.Verify();
        return new Obj
        {
            ["agent"] = desk.AgentId,
            ["model"] = desk.Models.Label,
            ["runs"] = rows.Take(Newest).Select(Described).ToList(),
            ["for_a_person"] = rows.Where(row => row.Text("handoff").Length > 0).Select(Described).ToList(),
            ["waiting"] = desk.Store.Waiting().Select(AskedFor).ToList(),
            ["unsettled"] = desk.Store.Unsettled().Select(AskedFor).ToList(),
            ["refunds"] = desk.Store.Refunds().Select(r => new Obj
            {
                ["order"] = r.Long("order_id"), ["amount"] = r.Num("amount"), ["approver"] = r.Text("approver"), ["key"] = r.Text("idempotency_key"),
            }).ToList(),
            ["audit"] = new Obj { ["records"] = desk.Store.AuditRows().Count, ["broken_at"] = broken == 0 ? null : broken },
            ["provider"] = Payments.Provider.Answer,
            ["paused"] = Guardrails.KillSwitchOn(),
        };
    }

    static Obj Described(Row row) => new()
    {
        ["run"] = Store.RunName(row.Long("id")), ["customer"] = row.Text("customer"), ["ticket"] = row.Text("ticket"),
        ["status"] = row.Text("status"), ["reply"] = row.Text("reply"), ["handoff"] = row.Text("handoff"), ["cost"] = row.Num("cost"),
        ["events"] = Json.Parse(row.Text("events")),
    };

    static Obj AskedFor(Row row) => new()
    {
        ["run"] = Store.RunName(row.Long("run_id")), ["customer"] = row.Text("customer"), ["order"] = row.Long("order_id"), ["amount"] = row.Num("amount"),
    };

    public static void Pause(bool on) => Environment.SetEnvironmentVariable(Guardrails.KillSwitch, on ? "1" : null);

    public static void EditFirstRecord(Desk desk, bool on) => desk.Store.Transaction(() =>
    {
        desk.Store.Exec("UPDATE audit SET customer = replace(customer, ?, '') || ? WHERE seq = 1", EditedMark, on ? EditedMark : "");
    });
}
