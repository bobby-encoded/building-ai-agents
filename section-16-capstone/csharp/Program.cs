
using System.Security.Cryptography;
using System.Text;
using LadleLoom;

Console.OutputEncoding = new UTF8Encoding(false);
try
{
    Config.Init();
    Telemetry.Start();
    if (args.Length > 0 && args[0] == "identity") return Identity.Run(args[1..]);
    if (args.Contains("--evals")) return await Evals.Run(args);
    if (args.Contains("--demo")) return await Demo.Run();
    if (args.Contains("--watch")) return await Watch.Run();
    if (args.Contains("--backlog")) return await Backlog.Run(args);
    if (args.Contains("--test")) return await Tests.Run();
    if (args.Contains("--client")) return await Client.Run();
    return await WebApp.Serve(args);
}
catch (DeskExit e)
{
    Console.Error.WriteLine(e.Message);
    return 1;
}
finally
{
    Telemetry.Stop();
}

static class WebApp
{
    static IResult Send(object? value, int status = 200) => Results.Text(Json.Dumps(value), "application/json", Encoding.UTF8, status);

    static IResult Fail(int status, string detail) => Send(new Obj { ["detail"] = detail }, status);

    static async Task<Obj?> Body(HttpRequest request)
    {
        try { return Json.Parse(await new StreamReader(request.Body, Encoding.UTF8).ReadToEndAsync()) as Obj; }
        catch (System.Text.Json.JsonException) { return null; }
    }

    static IResult Invalid(string field) => Fail(422, $"{field} is required");

    public static async Task<int> Serve(string[] args)
    {
        var token = Environment.GetEnvironmentVariable("DESK_TOKEN") ?? "";
        if (Environment.GetEnvironmentVariable("DESK_REQUIRE_TOKEN") == "1" && token.Length == 0)
            throw new DeskExit("DESK_TOKEN isn't set. A deployed desk must not be open to everyone (see the Deploy part of the README).");
        var (desk, idp) = Wiring.OpenDesk(Environment.GetEnvironmentVariable("DESK_DB") is { Length: > 0 } db ? db
            : Path.Combine(Directory.GetCurrentDirectory(), "desk.sqlite3"));

        Console.Error.WriteLine($"support desk · {desk.AgentId} · model: {desk.Models.Label}" +
                                (idp is not null ? " · /login: local stand-in" : " · identity provider: public key only"));
        await Build(desk, idp, token, args).RunAsync();
        return 0;
    }

    public static WebApplication Build(Desk desk, IdentityProvider? idp, string token, string[] args, bool quiet = false)
    {
        var statuses = new Dictionary<string, int>
        {
            ["decided"] = 200, ["already decided"] = 409, ["settle first"] = 409, ["payment failed"] = 502, ["payment unknown"] = 502,
            ["settled"] = 200, ["can't settle"] = 409, ["not allowed"] = 403, ["no such refund"] = 404,
        };
        var builder = WebApplication.CreateBuilder(args);
        if (quiet) builder.Logging.ClearProviders();
        var app = builder.Build();

        string? Staff(string userToken, out string why)
        {
            var (claims, problem) = desk.Verifier.Verify(userToken, desk.Now());
            if (claims is null || !claims.Scopes.Contains("refunds:approve"))
            {
                why = problem.Length > 0 ? problem : "needs a staff token";
                return null;
            }
            why = "";
            return claims.Subject;
        }

        app.MapGet("/health", () => Send(new Obj { ["ok"] = true }));

        var api = app.MapGroup("").AddEndpointFilter(async (context, next) =>
        {
            var sent = context.HttpContext.Request.Headers.Authorization.ToString();
            if (token.Length > 0 && !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(sent), Encoding.UTF8.GetBytes($"Bearer {token}")))
                return Fail(401, "missing or wrong service token");
            return await next(context);
        });

        api.MapPost("/login", async (HttpRequest request) =>
        {
            if (await Body(request) is not { } body || body.Get("name") is not string name) return Invalid("name");
            if (idp is null) return Fail(404, "no stand-in login: sign in with the identity provider");
            var token = Wiring.StandInLogin(idp, name, body.Get("role") as string ?? "customer", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            if (token is null) return Fail(403, $"{name} isn't on the staff list (data/staff.json)");
            return Send(new Obj { ["token"] = token, ["stand_in"] = true });
        });

        api.MapPost("/tickets", async (HttpRequest request) =>
        {
            if (await Body(request) is not { } body || body.Get("text") is not string text) return Invalid("text");
            var run = await desk.TicketAsync(request.Headers["X-User-Token"].ToString(), text);
            if (run.Status == "unauthorised") return Fail(401, "sign in again");
            return Send(Views.Customer(run));
        });

        api.MapPost("/approvals/{run}", async (string run, HttpRequest request) =>
        {
            if (await Body(request) is not { } body || body.Get("approve") is not bool approve) return Invalid("approve");
            var decision = await desk.DecideAsync(run, request.Headers["X-User-Token"].ToString(), approve);
            if (decision.Run is null) return Fail(statuses[decision.Outcome], decision.Note);
            return Send(Views.Staff(decision.Run, decision.Note), statuses[decision.Outcome]);
        });

        api.MapPost("/approvals/{run}/settle", async (string run, HttpRequest request) =>
        {
            if (await Body(request) is not { } body || body.Get("paid") is not bool paid) return Invalid("paid");
            var decision = await desk.SettleAsync(run, request.Headers["X-User-Token"].ToString(), paid);
            if (decision.Run is null) return Fail(statuses[decision.Outcome], decision.Note);
            return Send(Views.Staff(decision.Run, decision.Note), statuses[decision.Outcome]);
        });

        api.MapGet("/runs/{run}", (string run, HttpRequest request) =>
        {
            var row = desk.Store.RunRow(Store.RunNumber(run));
            var (claims, _) = desk.Verifier.Verify(request.Headers["X-User-Token"].ToString(), desk.Now());
            if (row is null || claims is null || (claims.Subject != row.Text("customer") && !claims.Scopes.Contains("refunds:approve")))
                return Fail(404, "no such run");
            var saved = new Run(row.Long("id"), row.Text("customer"), row.Text("ticket"))
            {
                Route = row.Text("route"), Status = row.Text("status"), Reply = row.Text("reply"), Handoff = row.Text("handoff"),
                Cites = ((List<object?>)Json.Parse(row.Text("cites"))!).Select(Fmt.Str).ToList(),
            };
            return Send(claims.Scopes.Contains("refunds:approve") ? Views.Staff(saved) : Views.Customer(saved));
        });

        api.MapGet("/audit", (HttpRequest request) =>
        {
            if (Staff(request.Headers["X-User-Token"].ToString(), out var why) is null) return Fail(403, why);
            var broken = desk.Audit.Verify();
            return Send(new Obj { ["intact"] = broken == 0, ["broken_at"] = broken == 0 ? null : broken, ["events"] = desk.Audit.Events() });
        });

        return app;
    }
}
