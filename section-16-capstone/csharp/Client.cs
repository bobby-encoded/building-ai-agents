
using System.Net.Http.Headers;
using System.Text;

namespace LadleLoom;

public static class Client
{
    static readonly string Url = Environment.GetEnvironmentVariable("DESK_URL") is { Length: > 0 } u ? u : "http://127.0.0.1:5000";
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(120) };

    static async Task<Obj> Call(string method, string path, Obj? body = null, string user = "")
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), Url + path);
        if (Environment.GetEnvironmentVariable("DESK_TOKEN") is { Length: > 0 } token)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (user.Length > 0) request.Headers.Add("X-User-Token", user);
        if (body is not null) request.Content = new StringContent(Json.Dumps(body), Encoding.UTF8, "application/json");
        using var response = await Http.SendAsync(request);
        var data = Json.Parse(await response.Content.ReadAsStringAsync()) as Obj ?? [];
        return response.IsSuccessStatusCode ? data : new Obj { ["error"] = (int)response.StatusCode, ["detail"] = data.Get("detail") ?? data.Get("note") };
    }

    public static async Task<int> Run()
    {
        var maya = (await Call("POST", "/login", new Obj { ["name"] = "maya" })).Text("token");
        var sam = (await Call("POST", "/login", new Obj { ["name"] = "sam", ["role"] = "approver" })).Text("token");
        var run = await Call("POST", "/tickets", new Obj { ["text"] = "Order 3141 arrived cracked. I'd like a refund." }, maya);
        var name = run.Text("run");
        Console.WriteLine($"ticket    {name}  {run.Text("status")}  {run.Text("reply")}");
        Console.WriteLine($"approve   as maya: {Fmt.Repr(await Call("POST", "/approvals/" + name, new Obj { ["approve"] = true }, maya))}");
        if (run.Text("status") != "waiting_approval")
        {
            Console.WriteLine("          nothing waits for approval: order 3141 was refunded on an earlier run (delete desk.sqlite3)");
            return 0;
        }
        var done = await Call("POST", "/approvals/" + name, new Obj { ["approve"] = true }, sam);
        Console.WriteLine($"approve   as sam:  {Fmt.Str(done.Get("status"))}  {Fmt.Str(done.Get("reply"))}");
        var again = await Call("POST", "/approvals/" + name, new Obj { ["approve"] = true }, sam);
        Console.WriteLine($"again     as sam:  {Fmt.Str(again.Get("error"))}  {Fmt.Str(again.Get("detail"))}");
        Console.WriteLine($"run       {Fmt.Repr(await Call("GET", "/runs/" + name, user: maya))}");
        var audit = await Call("GET", "/audit", user: sam);
        var events = audit.List("events").Cast<Obj>().ToList();
        var approvers = events.Where(e => e.Get("decision") as string == "paid").Select(e => e.Text("approver")).Distinct().OrderBy(a => a, StringComparer.Ordinal).ToList();
        Console.WriteLine($"audit     intact={Fmt.Str(audit.Get("intact"))}  events={events.Count}  approvals by: {Fmt.Repr(approvers)}");
        return 0;
    }
}
