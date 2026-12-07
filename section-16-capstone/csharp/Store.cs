
using System.Data.Common;
using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace LadleLoom;

public sealed class Row : Dictionary<string, object?>
{
    public long Long(string key) => Convert.ToInt64(this[key], CultureInfo.InvariantCulture);
    public double Num(string key) => Convert.ToDouble(this[key], CultureInfo.InvariantCulture);
    public string Text(string key) => Convert.ToString(this[key], CultureInfo.InvariantCulture) ?? "";
}

public class Store : IDisposable
{
    public const double PayTimeout = 10.0;

    const string Schema = """
        CREATE TABLE IF NOT EXISTS runs (
          id INTEGER PRIMARY KEY AUTOINCREMENT, customer TEXT NOT NULL, ticket TEXT NOT NULL, route TEXT NOT NULL DEFAULT '',
          status TEXT NOT NULL DEFAULT 'working', reply TEXT NOT NULL DEFAULT '', cites TEXT NOT NULL DEFAULT '[]',
          handoff TEXT NOT NULL DEFAULT '', model TEXT NOT NULL DEFAULT '', cost REAL NOT NULL DEFAULT 0,
          seconds REAL NOT NULL DEFAULT 0, estimated INTEGER NOT NULL DEFAULT 0, created_at INTEGER NOT NULL,
          events TEXT NOT NULL DEFAULT '[]', trace TEXT NOT NULL DEFAULT '');
        CREATE TABLE IF NOT EXISTS turns (
          id INTEGER PRIMARY KEY AUTOINCREMENT, customer TEXT NOT NULL, role TEXT NOT NULL, text TEXT NOT NULL,
          run_id INTEGER NOT NULL, at INTEGER NOT NULL, note TEXT NOT NULL DEFAULT '');
        CREATE TABLE IF NOT EXISTS counters (
          customer TEXT NOT NULL, day TEXT NOT NULL, n INTEGER NOT NULL, PRIMARY KEY (customer, day));
        CREATE TABLE IF NOT EXISTS approvals (
          run_id INTEGER PRIMARY KEY, order_id INTEGER NOT NULL, amount REAL NOT NULL, customer TEXT NOT NULL,
          status TEXT NOT NULL, approver TEXT NOT NULL DEFAULT '', decided_at INTEGER NOT NULL DEFAULT 0);
        CREATE TABLE IF NOT EXISTS refunds (
          order_id INTEGER NOT NULL, action TEXT NOT NULL, amount REAL NOT NULL, run_id INTEGER NOT NULL,
          approver TEXT NOT NULL, idempotency_key TEXT NOT NULL, at INTEGER NOT NULL, status TEXT NOT NULL DEFAULT 'pending',
          PRIMARY KEY (order_id, action));
        CREATE TABLE IF NOT EXISTS memories (
          id INTEGER PRIMARY KEY AUTOINCREMENT, customer TEXT NOT NULL, fact TEXT NOT NULL, run_id INTEGER NOT NULL,
          saved_at INTEGER NOT NULL, expires_at INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS audit (
          seq INTEGER PRIMARY KEY, at INTEGER NOT NULL, actor TEXT NOT NULL, customer TEXT NOT NULL, run_id INTEGER NOT NULL,
          event TEXT NOT NULL, mac TEXT NOT NULL);
        """;

    public static string RunName(long runId) => $"r-{runId.ToString("0000", CultureInfo.InvariantCulture)}";

    public static long RunNumber(string name) =>
        name.StartsWith("r-", StringComparison.Ordinal) && name.Length > 2 && name[2..].All(char.IsAsciiDigit)
        && long.TryParse(name[2..], NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;

    public string Path { get; }
    readonly DbConnection db;
    readonly object gate = new();
    readonly IPostgresBuild? postgres;
    DbTransaction? tx;

    public Store(string path = ":memory:")
    {
        Path = path;
        if (path.StartsWith("postgresql://", StringComparison.Ordinal))
        {
            postgres = Builds.Postgres();
            db = new NpgsqlConnection(ConnectionString(path));
            db.Open();
            Transaction(() => { Exec(postgres.Schema()); });
            return;
        }
        db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        if (path != ":memory:") Exec("PRAGMA journal_mode=WAL");
        Exec(Schema);
    }

    static string ConnectionString(string url)
    {
        var uri = new Uri(url);
        var user = Uri.UnescapeDataString(uri.UserInfo).Split(':', 2);
        var options = System.Web.HttpUtility.ParseQueryString(uri.Query)["options"];
        return new NpgsqlConnectionStringBuilder
        {
            Host = uri.Host, Port = uri.Port > 0 ? uri.Port : 5432, Database = uri.AbsolutePath.TrimStart('/'),
            Username = user[0], Password = user.Length > 1 ? user[1] : null, Options = options, Pooling = false,
        }.ToString();
    }

    public T Transaction<T>(Func<T> work)
    {
        lock (gate)
        {
            if (tx is not null) return work();
            tx = db is SqliteConnection sqlite ? sqlite.BeginTransaction(deferred: false) : db.BeginTransaction();
            if (postgres is not null) Exec(postgres.LockSql());
            try
            {
                var result = work();
                tx.Commit();
                return result;
            }
            catch
            {
                tx.Rollback();
                throw;
            }
            finally
            {
                tx.Dispose();
                tx = null;
            }
        }
    }

    public void Transaction(Action work) => Transaction(() => { work(); return 0; });

    DbCommand Command(string sql, object?[] args)
    {
        var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        if (postgres is not null)
        {
            cmd.CommandText = postgres.Placeholders(sql);
            foreach (var arg in args)
            {
                var parameter = cmd.CreateParameter();
                parameter.Value = arg ?? DBNull.Value;
                cmd.Parameters.Add(parameter);
            }
            return cmd;
        }
        var text = new StringBuilder();
        var i = 0;
        foreach (var c in sql)
        {
            if (c != '?') { text.Append(c); continue; }
            text.Append("$p").Append(i);
            ((SqliteCommand)cmd).Parameters.AddWithValue($"$p{i}", args[i] ?? DBNull.Value);
            i++;
        }
        cmd.CommandText = text.ToString();
        return cmd;
    }

    public int Exec(string sql, params object?[] args)
    {
        lock (gate)
        {
            using var cmd = Command(sql, args);
            return cmd.ExecuteNonQuery();
        }
    }

    public List<Row> Query(string sql, params object?[] args)
    {
        lock (gate)
        {
            using var cmd = Command(sql, args);
            using var reader = cmd.ExecuteReader();
            var rows = new List<Row>();
            while (reader.Read())
            {
                var row = new Row();
                for (var i = 0; i < reader.FieldCount; i++) row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                rows.Add(row);
            }
            return rows;
        }
    }

    public Row? One(string sql, params object?[] args) => Query(sql, args).FirstOrDefault();

    public object? Scalar(string sql, params object?[] args)
    {
        lock (gate)
        {
            using var cmd = Command(sql, args);
            var value = cmd.ExecuteScalar();
            return value is DBNull ? null : value;
        }
    }

    public void Close()
    {
        lock (gate) db.Close();
    }

    public void Dispose()
    {
        Close();
        db.Dispose();
        GC.SuppressFinalize(this);
    }

    public long NewRun(string customer, string ticket, long now) =>
        Transaction(() => Convert.ToInt64(Scalar("INSERT INTO runs (customer, ticket, created_at) VALUES (?, ?, ?) RETURNING id",
            customer, ticket, now), CultureInfo.InvariantCulture));

    public void SaveRun(Run run) => Transaction(() =>
    {
        Exec("UPDATE runs SET route=?, status=?, reply=?, cites=?, handoff=?, model=?, cost=?, seconds=?, estimated=?, events=?, trace=? WHERE id=?",
            run.Route, run.Status, run.Reply, Json.Dumps(run.Cites), run.Handoff, run.Model, run.Cost, run.Seconds,
            run.Estimated ? 1 : 0, Json.Dumps(run.Events), run.Trace, run.Id);
    });

    public void UpdateReply(long runId, string status, string reply, string handoff = "") =>
        Transaction(() => { Exec("UPDATE runs SET status=?, reply=?, handoff=? WHERE id=?", status, reply, handoff, runId); });

    public Row? RunRow(long runId) => One("SELECT * FROM runs WHERE id=?", runId);

    public List<Row> AllRuns() => Query("SELECT * FROM runs ORDER BY id");

    public long CountTicket(string customer, string day) =>
        Transaction(() => Convert.ToInt64(Scalar("INSERT INTO counters (customer, day, n) VALUES (?, ?, 1) " +
            "ON CONFLICT (customer, day) DO UPDATE SET n = counters.n + 1 RETURNING n", customer, day), CultureInfo.InvariantCulture));

    public List<(string Role, string Text, string Note, string Status)> History(string customer, long since, int limit)
    {
        var rows = Query("SELECT t.role, t.text, t.note, r.status FROM turns t JOIN runs r ON r.id = t.run_id " +
                         "WHERE t.customer=? AND t.at>=? ORDER BY t.id DESC LIMIT ?", customer, since, limit);
        rows.Reverse();
        return [.. rows.Select(r => (r.Text("role"), r.Text("text"), r.Text("note"), r.Text("status")))];
    }

    public void AddTurns(string customer, long runId, string ticket, string reply, string note, long now) => Transaction(() =>
    {
        Exec("INSERT INTO turns (customer, role, text, run_id, at) VALUES (?, 'user', ?, ?, ?)", customer, ticket, runId, now);
        Exec("INSERT INTO turns (customer, role, text, run_id, at, note) VALUES (?, 'assistant', ?, ?, ?, ?)", customer, reply, runId, now, note);
    });

    public void AddMemory(string customer, string fact, long runId, long now, long expiresAt) => Transaction(() =>
        Exec("INSERT INTO memories (customer, fact, run_id, saved_at, expires_at) VALUES (?, ?, ?, ?, ?)", customer, fact, runId, now, expiresAt));

    public List<(string Fact, string Run)> Memories(string customer, long now) =>
        [.. Query("SELECT fact, run_id FROM memories WHERE customer=? AND expires_at>? ORDER BY id", customer, now)
            .Select(r => (r.Text("fact"), RunName(r.Long("run_id"))))];

    public int Forget(string customer) => Transaction(() => Exec("DELETE FROM memories WHERE customer=?", customer));

    public virtual string RequestRefund(long runId, string customer, int orderId, double amount) => Transaction(() =>
    {
        if (One("SELECT 1 FROM refunds WHERE order_id=? AND action='refund' AND status='paid'", orderId) is not null) return "already_refunded";
        if (One("SELECT 1 FROM approvals WHERE order_id=? AND status IN ('waiting', 'paying', 'unknown')", orderId) is not null) return "already_waiting";
        Exec("INSERT INTO approvals (run_id, order_id, amount, customer, status) VALUES (?, ?, ?, ?, 'waiting')",
            runId, orderId, amount, customer);
        return "waiting";
    });

    public Row? Approval(long runId) => One("SELECT * FROM approvals WHERE run_id=?", runId);

    public List<Row> Waiting() => Query("SELECT * FROM approvals WHERE status='waiting' ORDER BY run_id");

    public List<Row> Unsettled() => Query("SELECT * FROM approvals WHERE status IN ('unknown', 'paying') ORDER BY run_id");

    public string RefundState(int orderId)
    {
        if (One("SELECT 1 FROM refunds WHERE order_id=? AND status='paid'", orderId) is not null) return "paid";
        if (One("SELECT 1 FROM approvals WHERE order_id=? AND status IN ('waiting', 'paying', 'unknown')", orderId) is not null) return "waiting for approval";
        return "none";
    }

    public virtual async Task<string> Decide(long runId, bool approve, string approver, double total, Action<int, double, string> pay,
        long now, double timeout = PayTimeout, Func<string, bool>? check = null)
    {
        var reserved = Transaction(() =>
        {
            var row = One("SELECT * FROM approvals WHERE run_id=?", runId);
            if (row is null) return ("missing", 0, 0.0, "");
            if (row.Text("status") is not ("waiting" or "unknown")) return ($"already {row.Text("status")}", 0, 0.0, "");
            var unknown = row.Text("status") == "unknown";
            var orderId = (int)row.Long("order_id");
            var amount = row.Num("amount");
            var key = $"refund:order:{orderId}";
            Exec("UPDATE approvals SET status='paying' WHERE run_id=?", runId);
            if (!approve && !unknown)
            {
                Exec("UPDATE approvals SET status='rejected', approver=?, decided_at=? WHERE run_id=?", approver, now, runId);
                return ("rejected", 0, 0.0, "");
            }
            if (approve && !unknown)
            {
                var refunded = Convert.ToDouble(Scalar("SELECT COALESCE(SUM(amount), 0) FROM refunds WHERE order_id=? AND status IN ('paid', 'pending')", orderId), CultureInfo.InvariantCulture);
                if (refunded > 0 || refunded + amount > total + 0.005)
                {
                    Exec("UPDATE approvals SET status='duplicate', approver=?, decided_at=? WHERE run_id=?", approver, now, runId);
                    return ("duplicate", 0, 0.0, "");
                }
                Exec("INSERT INTO refunds (order_id, action, amount, run_id, approver, idempotency_key, at, status) VALUES (?, 'refund', ?, ?, ?, ?, ?, 'pending') " +
                     "ON CONFLICT (order_id, action) DO UPDATE SET amount=excluded.amount, run_id=excluded.run_id, approver=excluded.approver, at=excluded.at, status='pending'",
                    orderId, amount, runId, approver, key, now);
                Exec("UPDATE approvals SET approver=?, decided_at=? WHERE run_id=?", approver, now, runId);
            }
            return (approve ? "pay" : "ask", orderId, amount, key);
        });
        var (result, order, money, idempotencyKey) = reserved;
        if (result == "ask")
        {
            var paid = await AskProvider(check, idempotencyKey, timeout);
            return Transaction(() =>
            {
                if (paid)
                {
                    Exec("UPDATE refunds SET status='paid' WHERE order_id=? AND action='refund'", order);
                    Exec("UPDATE approvals SET status='paid' WHERE run_id=?", runId);
                    return "settled";
                }
                Exec("UPDATE approvals SET status='unknown' WHERE run_id=?", runId);
                return "unsettled";
            });
        }
        if (result != "pay") return result;
        var (outcome, why) = await SendPayment(pay, order, money, idempotencyKey, timeout);
        return Transaction(() =>
        {
            if (outcome == "declined")
            {
                Exec("UPDATE refunds SET status='failed' WHERE order_id=? AND action='refund'", order);
                Exec("UPDATE approvals SET status='waiting', approver='', decided_at=0 WHERE run_id=?", runId);
                return $"failed: {why}";
            }
            if (outcome == "unknown")
            {
                Exec("UPDATE approvals SET status='unknown' WHERE run_id=?", runId);
                return $"unknown: {why}";
            }
            Exec("UPDATE refunds SET status='paid' WHERE order_id=? AND action='refund'", order);
            Exec("UPDATE approvals SET status='paid', approver=?, decided_at=? WHERE run_id=?", approver, now, runId);
            return "paid";
        });
    }

    public async Task<string> Settle(long runId, bool paid, long now, double timeout = PayTimeout, Func<string, bool>? check = null)
    {
        string Settleable()
        {
            var row = One("SELECT * FROM approvals WHERE run_id=?", runId);
            if (row is null) return "missing";
            if (row.Text("status") is not ("unknown" or "paying")) return $"already {row.Text("status")}";
            if (row.Text("status") == "paying" && now - row.Long("decided_at") <= timeout) return "in flight";
            return "";
        }

        var (stop, orderId) = Transaction(() =>
        {
            var problem = Settleable();
            if (problem.Length > 0) return (problem, 0);
            var order = (int)One("SELECT order_id FROM approvals WHERE run_id=?", runId)!.Long("order_id");
            if (paid)
            {
                Exec("UPDATE refunds SET status='paid' WHERE order_id=? AND action='refund'", order);
                Exec("UPDATE approvals SET status='paid' WHERE run_id=?", runId);
                return ("paid", order);
            }
            return ("", order);
        });
        if (stop.Length > 0) return stop;
        if (await AskProvider(check, $"refund:order:{orderId}", timeout)) return "provider says paid";
        return Transaction(() =>
        {
            var problem = Settleable();
            if (problem.Length > 0) return problem;
            Exec("UPDATE refunds SET status='failed' WHERE order_id=? AND action='refund'", orderId);
            Exec("UPDATE approvals SET status='waiting', approver='', decided_at=0 WHERE run_id=?", runId);
            return "unpaid";
        });
    }

    public static async Task<(string Outcome, string Why)> SendPayment(Action<int, double, string> pay, int orderId, double amount, string key, double timeout)
    {
        using var span = Telemetry.Source.StartActivity("payment refund", System.Diagnostics.ActivityKind.Client);
        span?.SetTag("app.payment.order_id", orderId);
        span?.SetTag("app.payment.idempotency_key", key);
        var (result, failed) = await Tools.CallWithTimeout(() =>
        {
            try
            {
                pay(orderId, amount, key);
                return new Obj { ["outcome"] = "paid", ["why"] = "" };
            }
            catch (Declined)
            {
                return new Obj { ["outcome"] = "declined", ["why"] = "the provider declined it" };
            }
        }, timeout);
        var (outcome, why) = result is null ? ("unknown", failed) : (result.Text("outcome"), result.Text("why"));
        span?.SetTag("app.payment.result", why.Length > 0 ? $"{outcome}: {why}" : outcome);
        if (outcome != "paid") span?.SetStatus(System.Diagnostics.ActivityStatusCode.Error, why);
        return (outcome, why);
    }

    public static async Task<bool> AskProvider(Func<string, bool>? check, string key, double timeout)
    {
        var (result, _) = await Tools.CallWithTimeout(() => new Obj { ["paid"] = (check ?? Payments.RefundPaid)(key) }, timeout);
        return result?.Get("paid") is true;
    }

    public List<Row> Refunds() => Query("SELECT * FROM refunds WHERE status='paid' ORDER BY at, order_id");

    public double Refunded(int orderId) =>
        Convert.ToDouble(Scalar("SELECT COALESCE(SUM(amount), 0) FROM refunds WHERE order_id=? AND status='paid'", orderId), CultureInfo.InvariantCulture);

    public List<Row> AuditRows() => Query("SELECT * FROM audit ORDER BY seq");
}
