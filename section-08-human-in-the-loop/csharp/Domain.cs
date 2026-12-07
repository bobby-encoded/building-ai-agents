using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace DurableAgents;


public sealed record Block(
    string Type,
    string? Text = null,
    string? Id = null,
    string? Name = null,
    string? InputJson = null,
    bool IsError = false,
    string? Signature = null,
    string? Data = null);

public sealed record Turn(string Role, List<Block> Blocks);

public sealed record TurnInput(string? Ticket, List<Block>? ToolResults);

public sealed record ToolWork(List<Block> Calls, List<Block> Done, bool? Approved = null, bool TimedOut = false);


public static class Desk
{
    public const string SystemPrompt =
        "You resolve support tickets for Ladle & Loom. Look up the order, check the refund policy, refund only if the "
        + "policy allows it, then notify the customer. Finish with one sentence saying what you did.";

    public static readonly HashSet<string> NeedsApproval = ["issue_refund"];

    public static readonly HashSet<string> HandOff = ["notify_customer"];

    public const int EmailTries = 3;

    public const double ApprovalTimeoutDays = 3.0;

    public const string Policy = "Items damaged in transit get a full refund within 30 days. Money arrives in 5-7 business days.";

    public const string RefundReason = "Delivered damaged in transit; the policy gives a full refund within 30 days.";

    private static readonly Dictionary<int, (string Item, decimal Total, string Status)> Orders = new()
    {
        [3141] = ("Ceramic pour-over set", 64.50m, "Delivered yesterday, damaged in transit"),
        [2718] = ("Linen throw blanket", 119.00m, "In transit, expected Friday"),
    };

    public static string DbPath => Path.Combine(Program.StateDir, "ledger.sqlite3");

    public static decimal TotalOf(int orderId)
    {
        return Orders[orderId].Total;
    }

    public static Block RunTool(Block call, string runId)
    {
        using JsonDocument input = JsonDocument.Parse(call.InputJson ?? "{}");
        JsonElement args = input.RootElement;
        string key = $"{runId}:{call.Id}";

        switch (call.Name)
        {
            case "lookup_order":
            {
                int orderId = args.GetProperty("order_id").GetInt32();
                if (!Orders.TryGetValue(orderId, out var order))
                {
                    return Result(call, $"Order {orderId} not found.", isError: true);
                }

                return Result(call, $"Order {orderId}: {order.Item}, total ${order.Total}. Status: {order.Status}.");
            }
            case "get_refund_policy":
            {
                return Result(call, Policy);
            }
            case "issue_refund":
            {
                int orderId = args.GetProperty("order_id").GetInt32();
                decimal amount = args.GetProperty("amount").GetDecimal();
                return IssueRefund(call, key, runId, orderId, amount);
            }
            case "notify_customer":
            {
                string message = args.GetProperty("message").GetString() ?? "";
                if (Chaos.EmailDown) throw new TransientException(503, "mail service unavailable (simulated)");
                RecordSideEffect(key, runId, "email", message.Length > 60 ? message[..60] : message);
                return Result(call, "Email sent.");
            }
            default:
            {
                return Result(call, $"Unknown tool {call.Name}", isError: true);
            }
        }
    }

    public static Block IssueRefund(Block call, string key, string runId, int orderId, decimal amount)
    {
        string money = amount.ToString("0.00", CultureInfo.InvariantCulture);
        using SqliteConnection conn = Open();
        bool claimed;
        using (SqliteTransaction tx = conn.BeginTransaction())
        {
            using SqliteCommand claim = conn.CreateCommand();
            claim.Transaction = tx;
            claim.CommandText = "INSERT OR IGNORE INTO refunds (order_id, amount, idempotency_key, run_id) VALUES ($order, $amount, $key, $run)";
            claim.Parameters.AddWithValue("$order", orderId);
            claim.Parameters.AddWithValue("$amount", (double)amount);
            claim.Parameters.AddWithValue("$key", key);
            claim.Parameters.AddWithValue("$run", runId);
            claimed = claim.ExecuteNonQuery() == 1;
            if (claimed)
            {
                using SqliteCommand pay = conn.CreateCommand();
                pay.Transaction = tx;
                pay.CommandText = "INSERT INTO ledger (idempotency_key, run_id, action, detail, created_at) VALUES ($key, $run, 'refund', $detail, $at)";
                pay.Parameters.AddWithValue("$key", key);
                pay.Parameters.AddWithValue("$run", runId);
                pay.Parameters.AddWithValue("$detail", $"refund ${money} for order {orderId}");
                pay.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
                pay.ExecuteNonQuery();
            }

            tx.Commit();
        }

        if (claimed)
        {
            Console.WriteLine($"      EFFECT refund: refund ${money} for order {orderId}");
            return Result(call, $"Refund issued. Reference RF-{orderId}.");
        }

        using SqliteCommand query = conn.CreateCommand();
        query.CommandText = "SELECT amount, idempotency_key FROM refunds WHERE order_id = $order";
        query.Parameters.AddWithValue("$order", orderId);
        using SqliteDataReader first = query.ExecuteReader();
        first.Read();
        string firstKey = first.GetString(1);
        if (firstKey == key)
        {
            Console.WriteLine($"      dedupe refund: key {key} already used -> no second refund, same response returned");
            return Result(call, $"Refund issued. Reference RF-{orderId}.");
        }

        Console.WriteLine($"      refused refund: order {orderId} already refunded under key {firstKey} -> no second refund");
        string paid = first.GetDouble(0).ToString("0.00", CultureInfo.InvariantCulture);
        return Result(call, $"Order {orderId} was already refunded: ${paid}, reference RF-{orderId}. No second refund. Don't retry.", isError: true);
    }

    public static string CustomerMessage(string status) => status switch
    {
        "waiting" => "We've checked your order and it qualifies for a refund. A person approves every refund; "
            + "you'll get an email within one business day.",
        "running" or "failed" => "We're working on your request. You'll get an email as soon as it's done.",
        _ => "Your request is complete. Check your email for the details.",
    };

    private static readonly Regex CardNumber = new(@"\b(?:\d[ -]?){12,18}(\d)[ -]?(\d)[ -]?(\d)[ -]?(\d)\b");

    public static string Redact(string text) =>
        CardNumber.Replace(text, m => $"[card ending {m.Groups[1].Value}{m.Groups[2].Value}{m.Groups[3].Value}{m.Groups[4].Value}]");

    public static Dictionary<string, object> ApprovalRequest(string runId, string ticket, JsonElement input, double daysLeft)
    {
        int orderId = input.GetProperty("order_id").GetInt32();
        decimal amount = input.GetProperty("amount").GetDecimal();
        string reason = input.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString()!.Trim() : "";
        bool found = Orders.TryGetValue(orderId, out var order);
        bool totalOk = found && Math.Abs(amount - order.Total) < 0.005m;
        string Money(decimal v) => v.ToString("0.00", CultureInfo.InvariantCulture);
        return new()
        {
            ["run_id"] = runId,
            ["action"] = $"refund ${Money(amount)} to the original payment method for order {orderId}",
            ["irreversible"] = true,
            ["reason"] = reason.Length > 0 ? reason : "(the agent gave no reason: decide from the evidence)",
            ["customer_said"] = Redact(ticket),
            ["order"] = found ? $"{orderId} · {order.Item} · ${Money(order.Total)} · {order.Status}" : $"{orderId} · not found",
            ["policy"] = Policy.Split(". ")[0] + ".",
            ["check"] = totalOk ? "amount equals the order total ✓" : "amount does NOT equal the order total ✗",
            ["on_approve"] = "the refund goes out once, and the customer is emailed",
            ["on_deny"] = "no refund; the customer is told a person will follow up",
            ["on_no_answer"] = $"in {daysLeft.ToString("0.0", CultureInfo.InvariantCulture)} days it times out: no refund, and a person follows up",
        };
    }

    public static List<string> RenderApproval(Dictionary<string, object> card)
    {
        (string Label, object Text)[] rows =
        [
            ("Wants to", $"{card["action"]}{((bool)card["irreversible"] ? "  (can't be undone)" : "")}"), ("Why", card["reason"]),
            ("Customer said", $"\"{card["customer_said"]}\""), ("Order", card["order"]), ("Policy", card["policy"]),
            ("Check", card["check"]), ("Approve", card["on_approve"]), ("Deny", card["on_deny"]), ("No answer", card["on_no_answer"]),
        ];
        return [$"Approval needed · run {card["run_id"]}", .. rows.Select(x => $"  {x.Label,-14} {x.Text}")];
    }

    public static (bool Approved, string By)? RecordDecision(string runId, bool approved, string by = "support-lead")
    {
        using SqliteConnection conn = Open();
        using SqliteCommand insert = conn.CreateCommand();
        insert.CommandText = "INSERT OR IGNORE INTO decisions (run_id, approved, by) VALUES ($run, $approved, $by)";
        insert.Parameters.AddWithValue("$run", runId);
        insert.Parameters.AddWithValue("$approved", approved ? 1 : 0);
        insert.Parameters.AddWithValue("$by", by);
        if (insert.ExecuteNonQuery() == 1) return null;
        using SqliteCommand query = conn.CreateCommand();
        query.CommandText = "SELECT approved, by FROM decisions WHERE run_id = $run";
        query.Parameters.AddWithValue("$run", runId);
        using SqliteDataReader reader = query.ExecuteReader();
        reader.Read();
        return (reader.GetInt64(0) == 1, reader.GetString(1));
    }

    public static void SaveTicket(string runId, string ticket)
    {
        using SqliteConnection conn = Open();
        using SqliteCommand insert = conn.CreateCommand();
        insert.CommandText = "INSERT OR IGNORE INTO tickets (run_id, ticket) VALUES ($run, $ticket)";
        insert.Parameters.AddWithValue("$run", runId);
        insert.Parameters.AddWithValue("$ticket", ticket);
        insert.ExecuteNonQuery();
    }

    public static string TicketOf(string runId)
    {
        using SqliteConnection conn = Open();
        using SqliteCommand query = conn.CreateCommand();
        query.CommandText = "SELECT ticket FROM tickets WHERE run_id = $run";
        query.Parameters.AddWithValue("$run", runId);
        return query.ExecuteScalar() as string ?? "";
    }

    public static Block HandToPerson(Block call, string runId, string error)
    {
        using SqliteConnection conn = Open();
        using SqliteCommand query = conn.CreateCommand();
        query.CommandText = "SELECT detail FROM ledger WHERE run_id = $run AND action = 'refund'";
        query.Parameters.AddWithValue("$run", runId);
        var refund = query.ExecuteScalar() is string detail ? Regex.Match(detail, @"\$([\d.]+) for order (\d+)") : Match.Empty;
        string about = refund.Success ? $"RF-{refund.Groups[2].Value} (${refund.Groups[1].Value}, order {refund.Groups[2].Value})" : "this ticket";
        RecordSideEffect($"{runId}:{call.Id}:handoff", runId, "handoff", $"email the customer by hand about {about}");
        return Result(call, $"Email failed after {EmailTries} tries ({error}). A person will email the customer. Don't retry.", isError: true);
    }

    public static List<string> Handoffs(string runId)
    {
        using SqliteConnection conn = Open();
        using SqliteCommand query = conn.CreateCommand();
        query.CommandText = "SELECT detail FROM ledger WHERE run_id = $run AND action = 'handoff' ORDER BY created_at";
        query.Parameters.AddWithValue("$run", runId);
        using SqliteDataReader reader = query.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read()) rows.Add(reader.GetString(0));
        return rows;
    }

    public static List<string> RenderHandoff(string runId, string task) =>
    [
        $"Needs a person · run {runId}",
        $"  {"What happened",-14} the refund went out; the confirmation email failed after {EmailTries} tries",
        $"  {"To do",-14} {task}",
        $"  {"Why a person",-14} a refund can't be taken back, so the job is finished forward, not undone",
    ];

    public static Block Result(Block call, string content, bool isError = false)
    {
        return new Block("tool_result", Text: content, Id: call.Id, Name: call.Name, IsError: isError);
    }

    private static void RecordSideEffect(string key, string runId, string action, string detail)
    {
        using SqliteConnection conn = Open();
        using SqliteCommand insert = conn.CreateCommand();
        insert.CommandText = "INSERT OR IGNORE INTO ledger (idempotency_key, run_id, action, detail, created_at) "
            + "VALUES ($key, $run, $action, $detail, $at)";
        insert.Parameters.AddWithValue("$key", key);
        insert.Parameters.AddWithValue("$run", runId);
        insert.Parameters.AddWithValue("$action", action);
        insert.Parameters.AddWithValue("$detail", detail);
        insert.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
        int inserted = insert.ExecuteNonQuery();

        if (inserted == 0)
        {
            Console.WriteLine($"      dedupe {action}: key {key} already used -> no second {action}, same response returned");
            return;
        }

        Console.WriteLine($"      EFFECT {action}: {detail}");
    }

    public static SqliteConnection Open()
    {
        var conn = new SqliteConnection($"Data Source={DbPath}");
        conn.Open();
        using SqliteCommand create = conn.CreateCommand();
        create.CommandText = "CREATE TABLE IF NOT EXISTS ledger (idempotency_key TEXT PRIMARY KEY, run_id TEXT NOT NULL, "
            + "action TEXT NOT NULL, detail TEXT NOT NULL, created_at TEXT NOT NULL);"
            + "CREATE TABLE IF NOT EXISTS refunds (order_id INTEGER PRIMARY KEY, amount REAL NOT NULL, "
            + "idempotency_key TEXT NOT NULL, run_id TEXT NOT NULL);"
            + "CREATE TABLE IF NOT EXISTS runs (run_id TEXT PRIMARY KEY, status TEXT NOT NULL, output TEXT, "
            + "live INTEGER NOT NULL DEFAULT 0, due_at TEXT);"
            + "CREATE TABLE IF NOT EXISTS decisions (run_id TEXT PRIMARY KEY, approved INTEGER NOT NULL, by TEXT NOT NULL);"
            + "CREATE TABLE IF NOT EXISTS tickets (run_id TEXT PRIMARY KEY, ticket TEXT NOT NULL);";
        create.ExecuteNonQuery();
        return conn;
    }

    public static (string Status, string? Output)? GetStatus(string runId)
    {
        using SqliteConnection conn = Open();
        using SqliteCommand query = conn.CreateCommand();
        query.CommandText = "SELECT status, output FROM runs WHERE run_id = $run";
        query.Parameters.AddWithValue("$run", runId);
        using SqliteDataReader reader = query.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        return (reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1));
    }

    public static void SetStatus(string runId, string status, string? output = null, bool? live = null)
    {
        using SqliteConnection conn = Open();
        using SqliteCommand upsert = conn.CreateCommand();
        upsert.CommandText = "INSERT INTO runs (run_id, status, output, live) VALUES ($run, $status, $output, $live) "
            + "ON CONFLICT(run_id) DO UPDATE SET status = $status, output = $output";
        upsert.Parameters.AddWithValue("$run", runId);
        upsert.Parameters.AddWithValue("$status", status);
        upsert.Parameters.AddWithValue("$output", (object?)output ?? DBNull.Value);
        upsert.Parameters.AddWithValue("$live", live == true ? 1 : 0);
        upsert.ExecuteNonQuery();
    }

    public static bool IsLiveRun(string runId)
    {
        using SqliteConnection conn = Open();
        using SqliteCommand query = conn.CreateCommand();
        query.CommandText = "SELECT live FROM runs WHERE run_id = $run";
        query.Parameters.AddWithValue("$run", runId);
        return query.ExecuteScalar() is long live && live == 1;
    }

    public static double ParkUntilDeadline(string runId)
    {
        using SqliteConnection conn = Open();
        using SqliteCommand save = conn.CreateCommand();
        save.CommandText = "UPDATE runs SET due_at = $due WHERE run_id = $run AND due_at IS NULL";
        save.Parameters.AddWithValue("$run", runId);
        save.Parameters.AddWithValue("$due", DateTimeOffset.UtcNow.AddDays(ApprovalTimeoutDays).ToString("O"));
        save.ExecuteNonQuery();
        return DaysLeft(runId, DateTimeOffset.UtcNow);
    }

    public static double DaysLeft(string runId, DateTimeOffset now)
    {
        using SqliteConnection conn = Open();
        using SqliteCommand query = conn.CreateCommand();
        query.CommandText = "SELECT due_at FROM runs WHERE run_id = $run";
        query.Parameters.AddWithValue("$run", runId);
        return query.ExecuteScalar() is string due ? (DateTimeOffset.Parse(due) - now).TotalDays : double.PositiveInfinity;
    }

    public static List<(string RunId, string Status, string? DueAt)> Runs()
    {
        using SqliteConnection conn = Open();
        using SqliteCommand query = conn.CreateCommand();
        query.CommandText = "SELECT run_id, status, due_at FROM runs ORDER BY rowid";
        using SqliteDataReader reader = query.ExecuteReader();
        var rows = new List<(string, string, string?)>();
        while (reader.Read())
        {
            rows.Add((reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)));
        }

        return rows;
    }
}

public static class Chaos
{
    public static string? CrashInTool { get; set; }

    public static bool Flaky { get; set; }

    public static bool EmailDown { get; set; }

    public static void MaybeCrash(string toolName)
    {
        if (CrashInTool != toolName)
        {
            return;
        }

        Console.WriteLine($"  CRASH    simulated kill -9 inside {toolName}, after its side effect, before the checkpoint");
        Console.Out.Flush();
        Environment.Exit(1);
    }
}
