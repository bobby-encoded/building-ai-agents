
using System.Diagnostics;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;

namespace AgentHarness;

public static class SaleDay
{
    public const long Second = 1_000, Minute = 60 * Second, Hour = 60 * Minute;
    public const int Workers = 2;
    public const long RestartAt = 19 * Minute, RestartFor = 30 * Second;
    public const long OverloadFrom = 30 * Minute, OverloadTo = 31 * Minute + 30 * Second;
    public const long LatencyBudget = 8_000;
    public const long CostBudget = 2_000_000;
    public const string Chatty = "leo";
    public const int ChattyTickets = 60;
    public const int Quiet = 10, RampStep = 20;
    public const long SpendCap = 300_000_000;

    public sealed class Rng(ulong seed)
    {
        ulong state = seed;
        public long Below(long n)
        {
            state = unchecked(state * 6364136223846793005UL + 1442695040888963407UL);
            return (long)((state >> 33) % (ulong)n);
        }
    }

    public sealed record Model(string Name, int Rpm, int Itpm, int Otpm, long PriceIn, long PriceOut, long Latency, long Spread);

    public static readonly Model Smart = new("smart", 80, 120_000, 20_000, 300, 1_500, 1_000, 900);
    public static readonly Model Fast = new("fast", 100, 200_000, 20_000, 100, 500, 400, 400);

    public sealed class Call(string role, Model model, long input, long prefix, long output, bool refund = false)
    {
        public string Role => role;
        public Model Model => model;
        public long Input => input;
        public long Prefix => prefix;
        public long Output => output;
        public bool Refund => refund;
    }

    public static readonly Call Plan = new("supervisor plans", Smart, 2_000, 1_600, 250);
    public static readonly Call RefundCall = new("refunds specialist", Smart, 2_000, 1_600, 250, refund: true);
    public static readonly Call Ship = new("shipping specialist", Smart, 2_000, 1_600, 250);
    public static readonly Call Reply = new("supervisor replies", Smart, 2_000, 1_600, 250);
    public static readonly Call Replan = new("supervisor replans", Smart, 2_000, 1_600, 250);
    public static readonly Call Answer = new("fast model answers", Fast, 1_200, 1_000, 150);

    public sealed class Ticket(int id, string customer, long arrival, bool hard)
    {
        public int Id => id;
        public string Customer => customer;
        public long Arrival => arrival;
        public bool Hard => hard;
        public List<Call> Plan = [];
        public int Step, Attempts;
        public bool Replanned, Failed, Waiting, Active;
        public long DoneAt = -1;
        public Ticket Copy() => new(id, customer, arrival, hard);
    }

    public static List<Ticket> SaleTickets(ulong seed = 17)
    {
        var rng = new Rng(seed);
        var raw = new List<(long Arrival, string Customer, bool Hard)>();
        for (var i = 0; i < 340; i++)
        {
            var arrival = rng.Below(10) < 4 ? rng.Below(10 * Minute) : rng.Below(Hour);
            raw.Add((arrival, $"c{i + 1:000}", rng.Below(100) < 45));
        }
        for (var i = 0; i < ChattyTickets; i++) raw.Add((2 * Minute + i * Second, Chatty, false));
        raw.Sort((a, b) => a.Arrival != b.Arrival ? a.Arrival.CompareTo(b.Arrival) : string.CompareOrdinal(a.Customer, b.Customer));
        return raw.Select((r, n) => new Ticket(n + 1, r.Customer, r.Arrival, r.Hard)).ToList();
    }

    public sealed record Setup(bool Queue = false, bool Bucket = false, bool Jitter = false, bool Fair = false,
        bool Route = false, bool Durable = false, string Cache = "off", bool CacheAware = false, string Ramp = "off",
        long SpendCapAt = 0, bool StopOnCap = false);

    public static readonly (string Title, Setup Setup)[] Rows =
    [
        ("before: no queue, naive retries", new Setup()),
        ("+ queue, 2 tickets at a time", new Setup(Queue: true)),
        ("+ jitter, retry budget (9.4)", new Setup(Queue: true, Jitter: true)),
        ("+ token buckets at the limits", new Setup(Queue: true, Bucket: true, Jitter: true)),
        ("+ fair turns per customer", new Setup(Queue: true, Bucket: true, Jitter: true, Fair: true)),
        ("+ cheap route, simple (9.9)", new Setup(Queue: true, Bucket: true, Jitter: true, Fair: true, Route: true)),
        ("+ durable state (7)", new Setup(Queue: true, Bucket: true, Jitter: true, Fair: true, Route: true, Durable: true)),
    ];
    public static Setup After => Rows[^1].Setup;

    public sealed class Bucket(long limit)
    {
        readonly long cap = limit * Minute / 6;
        long level = limit * Minute / 6, at;

        void Refill(long now)
        {
            level = Math.Min(cap, level + (now - at) * limit);
            at = now;
        }

        public long Wait(long now, long n)
        {
            Refill(now);
            var shortBy = n * Minute - level;
            return shortBy <= 0 ? 0 : (shortBy + limit - 1) / limit;
        }

        public void Take(long n) => level = Math.Max(0, level - n * Minute);
    }

    public sealed class Limits(Model model)
    {
        public readonly Bucket Requests = new(model.Rpm), Input = new(model.Itpm), Output = new(model.Otpm);
        public long Wait(long now, long counted, long output) =>
            Math.Max(Requests.Wait(now, 1), Math.Max(Input.Wait(now, counted), Output.Wait(now, output)));
        public void Take(long counted, long output)
        {
            Requests.Take(1);
            Input.Take(counted);
            Output.Take(output);
        }
    }

    public sealed record Error(int Status, string Code, long? RetryAfter);

    public sealed class Provider(Setup setup)
    {
        readonly Rng rng = new(99);
        readonly Dictionary<string, Limits> limits = new() { [Smart.Name] = new Limits(Smart), [Fast.Name] = new Limits(Fast) };
        public readonly Dictionary<(string Model, long Minute), int> Accepted = [];
        long spent;

        public Error? Send(long now, Call call, long counted, long cost)
        {
            if (setup.SpendCapAt > 0 && spent >= setup.SpendCapAt) return new Error(429, "enforced_spend_limit_reached", null);
            if (now >= OverloadFrom && now < OverloadTo && ReferenceEquals(call.Model, Smart) && rng.Below(2) == 0)
                return new Error(529, "overloaded_error", null);
            var minute = now / Minute;
            if (setup.Ramp != "off")
            {
                var before = Accepted.GetValueOrDefault((call.Model.Name, minute - 1), minute == 0 ? Quiet : 0);
                if (Accepted.GetValueOrDefault((call.Model.Name, minute), 0) >= Math.Max(Quiet, before) + RampStep)
                    return new Error(429, "ramp_limit_exceeded", (minute + 1) * Minute - now);
            }
            var mine = limits[call.Model.Name];
            var wait = mine.Wait(now, counted, call.Output);
            if (wait > 0)
            {
                mine.Requests.Take(1);
                return new Error(429, "rate_limit_exceeded", (wait + Second - 1) / Second * Second);
            }
            mine.Take(counted, call.Output);
            Accepted[(call.Model.Name, minute)] = Accepted.GetValueOrDefault((call.Model.Name, minute), 0) + 1;
            spent += cost;
            return null;
        }
    }

    public sealed class Result(List<Ticket> tickets)
    {
        public List<Ticket> Tickets => tickets;
        public int Errors429, Ramp429, Overloaded, Retries, RetriesAfterCap, Calls, RefundTwice, PeakQueue, PeakInFlight;
        public long Spent, BusiestTen;

        public List<Ticket> Answered() => tickets.Where(t => t.DoneAt >= 0).ToList();
        public int FailedCount() => tickets.Count(t => t.Failed);
        public int WaitingCount() => tickets.Count(t => t.DoneAt < 0 && !t.Failed);
        public int InTheHour() => tickets.Count(t => t.DoneAt >= 0 && t.DoneAt <= Hour);

        public long P95(string who = "")
        {
            var times = tickets.Where(t => who != "others" || t.Customer != Chatty)
                .Select(t => t.DoneAt >= 0 ? t.DoneAt - t.Arrival : 1L << 62).Order().ToList();
            var p = times[(95 * times.Count + 99) / 100 - 1];
            return p == 1L << 62 ? -1 : p;
        }

        public long CostPerTicket()
        {
            var n = Answered().Count;
            return n > 0 ? Spent / n : 0;
        }
    }

    public static List<Call> PlanFor(Ticket t, Setup setup) =>
        setup.Route && !t.Hard ? [Answer] : t.Hard ? [Plan, RefundCall, Ship, Reply] : [Plan, Ship, Reply];

    public static Result Simulate(Setup setup, List<Ticket>? source = null)
    {
        var tickets = (source ?? SaleTickets()).Select(t => t.Copy()).ToList();
        foreach (var t in tickets) t.Plan = PlanFor(t, setup);
        var o = new Result(tickets);
        var provider = new Provider(setup);
        var ours = new Dictionary<string, Limits> { [Smart.Name] = new Limits(Smart), [Fast.Name] = new Limits(Fast) };
        var rng = new Rng(7);
        var events = new PriorityQueue<(string Kind, int Id, int Epoch), (long Time, long Seq)>();
        long seq = 0;
        int epoch = 0, free = Workers, budget = 100, flying = 0;
        bool restarting = false, paused = false;
        var sent = new Dictionary<(string, long), int>();
        var fifo = new LinkedList<int>();
        var byCustomer = new Dictionary<string, LinkedList<int>>();
        var ring = new List<string>();
        var held = new List<int>();
        var refunded = new HashSet<int>();
        var cacheCalls = new Dictionary<string, int>();

        void At(long time, string kind, int id = 0) => events.Enqueue((kind, id, epoch), (time, ++seq));
        int Queued() => fifo.Count + byCustomer.Values.Sum(q => q.Count);

        void Enqueue(Ticket t, bool front = false)
        {
            if (setup.Fair)
            {
                if (!byCustomer.TryGetValue(t.Customer, out var q)) byCustomer[t.Customer] = q = new LinkedList<int>();
                if (front) q.AddFirst(t.Id); else q.AddLast(t.Id);
                if (!ring.Contains(t.Customer)) { if (front) ring.Insert(0, t.Customer); else ring.Add(t.Customer); }
            }
            else if (front) fifo.AddFirst(t.Id);
            else fifo.AddLast(t.Id);
            o.PeakQueue = Math.Max(o.PeakQueue, Queued());
        }

        int NextTicket()
        {
            if (!setup.Fair) { var first = fifo.First!.Value; fifo.RemoveFirst(); return first; }
            var customer = ring[0];
            ring.RemoveAt(0);
            var q = byCustomer[customer];
            var id = q.First!.Value;
            q.RemoveFirst();
            if (q.Count > 0) ring.Add(customer);
            return id;
        }

        void Dispatch(long now)
        {
            while (setup.Queue && free > 0 && !restarting && !paused && Queued() > 0)
            {
                free--;
                Start(tickets[NextTicket() - 1], now);
            }
        }

        void Start(Ticket t, long now)
        {
            t.Active = true;
            flying++;
            o.PeakInFlight = Math.Max(o.PeakInFlight, flying);
            At(now, "try", t.Id);
        }

        void Release(Ticket t, long now)
        {
            t.Active = false;
            flying--;
            if (setup.Queue) { free++; Dispatch(now); }
        }

        (long, long, long) CountedInput(Call call, bool hit)
        {
            var price = call.Model.PriceIn;
            if (setup.Cache == "off") return (call.Input, call.Input, call.Input * price);
            var rest = call.Input - call.Prefix;
            long cost, providerCounts;
            if (hit)
            {
                cost = rest * price + call.Prefix * price / 10;
                providerCounts = setup.Cache == "uncounted" ? rest : call.Input;
            }
            else
            {
                cost = rest * price + call.Prefix * price * 5 / 4;
                providerCounts = call.Input;
            }
            return (providerCounts, setup.CacheAware ? providerCounts : call.Input, cost);
        }

        void TryCall(Ticket t, long now)
        {
            var call = t.Plan[t.Step];
            var name = call.Model.Name;
            var n = cacheCalls.GetValueOrDefault(name, 0);
            var hit = n % 5 != 0;
            var (counted, oursCount, inputCost) = CountedInput(call, hit);
            var minute = now / Minute;
            if (setup.Bucket)
            {
                var wait = ours[name].Wait(now, oursCount, call.Output);
                if (setup.Ramp == "stepped")
                {
                    var before = sent.GetValueOrDefault((name, minute - 1), minute == 0 ? Quiet : 0);
                    if (sent.GetValueOrDefault((name, minute), 0) >= Math.Max(Quiet, before) + RampStep)
                        wait = Math.Max(wait, (minute + 1) * Minute - now);
                }
                if (wait > 0) { At(now + wait, "try", t.Id); return; }
                ours[name].Take(oursCount, call.Output);
            }
            sent[(name, minute)] = sent.GetValueOrDefault((name, minute), 0) + 1;
            cacheCalls[name] = n + 1;
            if (t.Attempts == 0) budget = Math.Min(100, budget + 1);
            var cost = inputCost + call.Output * call.Model.PriceOut;
            var error = provider.Send(now, call, counted, cost);
            if (error is null)
            {
                o.Calls++;
                o.Spent += cost;
                At(now + call.Model.Latency + rng.Below(call.Model.Spread), "done", t.Id);
                return;
            }
            OnError(t, error, now);
        }

        void OnError(Ticket t, Error error, long now)
        {
            if (error.Status == 529) o.Overloaded++;
            else
            {
                o.Errors429++;
                if (error.Code == "ramp_limit_exceeded") o.Ramp429++;
            }
            var cap = error.Code == "enforced_spend_limit_reached";
            if (cap && setup.StopOnCap)
            {
                paused = true;
                t.Waiting = true;
                t.Attempts = 0;
                Release(t, now);
                return;
            }
            if (!setup.Jitter)
            {
                if (t.Attempts + 1 < 5)
                {
                    t.Attempts++;
                    o.Retries++;
                    if (cap) o.RetriesAfterCap++;
                    At(now + Second, "try", t.Id);
                    return;
                }
            }
            else if (t.Attempts + 1 < 3 && budget >= 10)
            {
                budget -= 10;
                var ceiling = Math.Min(8 * Second, Second / 2 * (1L << t.Attempts));
                var delay = Math.Max(error.RetryAfter ?? 0, rng.Below(ceiling + 1));
                t.Attempts++;
                o.Retries++;
                if (cap) o.RetriesAfterCap++;
                At(now + delay, "try", t.Id);
                return;
            }
            CallFailed(t, now);
        }

        void CallFailed(Ticket t, long now)
        {
            t.Attempts = 0;
            if (ReferenceEquals(t.Plan[0], Plan) && !t.Replanned)
            {
                t.Replanned = true;
                t.Plan.Insert(t.Step, Replan);
                At(now, "try", t.Id);
                return;
            }
            t.Failed = true;
            Release(t, now);
        }

        void Done(Ticket t, long now)
        {
            if (t.Plan[t.Step].Refund)
            {
                if (!refunded.Add(t.Id)) o.RefundTwice++;
            }
            t.Step++;
            t.Attempts = 0;
            if (t.Step < t.Plan.Count) { At(now, "try", t.Id); return; }
            t.DoneAt = now;
            Release(t, now);
        }

        void Restart(long now)
        {
            epoch++;
            restarting = true;
            var flyingNow = tickets.Where(t => t.Active).ToList();
            foreach (var t in flyingNow)
            {
                t.Attempts = 0;
                if (!setup.Durable)
                {
                    t.Step = 0;
                    t.Replanned = false;
                    t.Plan = PlanFor(t, setup);
                }
            }
            flying = 0;
            for (var i = flyingNow.Count - 1; i >= 0; i--)
            {
                var t = flyingNow[i];
                t.Active = false;
                if (setup.Queue) Enqueue(t, front: true);
                else held.Insert(0, t.Id);
            }
            if (setup.Queue) free = Workers;
            At(now + RestartFor, "resume");
        }

        foreach (var t in tickets) At(t.Arrival, "arrive", t.Id);
        At(RestartAt, "restart");
        while (events.TryDequeue(out var e, out var when))
        {
            var now = when.Time;
            var t = e.Id > 0 ? tickets[e.Id - 1] : null;
            if ((e.Kind == "try" || e.Kind == "done") && e.Epoch != epoch) continue;
            switch (e.Kind)
            {
                case "arrive":
                    if (setup.Queue) { Enqueue(t!); Dispatch(now); }
                    else if (restarting) held.Add(t!.Id);
                    else Start(t!, now);
                    break;
                case "try": TryCall(t!, now); break;
                case "done": Done(t!, now); break;
                case "restart": Restart(now); break;
                case "resume":
                    restarting = false;
                    foreach (var id in held) Start(tickets[id - 1], now);
                    held.Clear();
                    Dispatch(now);
                    break;
            }
        }
        var lastMinute = provider.Accepted.Keys.Max(k => k.Minute);
        var smart = Enumerable.Range(0, (int)lastMinute + 1).Select(m => (long)provider.Accepted.GetValueOrDefault((Smart.Name, m), 0)).ToList();
        o.BusiestTen = Enumerable.Range(0, smart.Count).Max(m => smart.Skip(m).Take(10).Sum());
        return o;
    }


    public static string Secs(long ms)
    {
        if (ms < 0) return "no reply";
        var tenths = (ms + 50) / 100;
        return $"{tenths / 10}.{tenths % 10}s";
    }

    public static string Dollars(long units)
    {
        var n = (units + 5_000) / 10_000;
        return $"${n / 10_000}.{n % 10_000:0000}";
    }

    public static string Tenths(long top, long bottom)
    {
        var n = bottom > 0 ? (top * 10 + bottom / 2) / bottom : 0;
        return $"{n / 10}.{n % 10}";
    }

    public static List<string> Table()
    {
        var lines = new List<string> { $"  {"",-31} {"429s",5} {"retries",7} {"failed",6} {"in 1 h",6} {"p95",8} {"p95 others",10} {"$/ticket",8} {"refund x2",9}" };
        foreach (var (title, setup) in Rows)
        {
            var r = Simulate(setup);
            lines.Add($"  {title,-31} {r.Errors429,5} {r.Retries,7} {r.FailedCount(),6} {r.InTheHour(),6} " +
                      $"{Secs(r.P95()),8} {Secs(r.P95("others")),10} {Dollars(r.CostPerTicket()),8} {r.RefundTwice,9}");
        }
        return lines;
    }

    public static string BudgetLine(Result r)
    {
        bool okCost = r.CostPerTicket() <= CostBudget, okTime = r.P95() >= 0 && r.P95() <= LatencyBudget;
        return $"section 9's budget: {Dollars(r.CostPerTicket())} a ticket {(okCost ? "✓" : "✗")} " +
               $"(≤ {Dollars(CostBudget)}), p95 {Secs(r.P95())} {(okTime ? "✓" : "✗")} (≤ {Secs(LatencyBudget)})";
    }

    public static List<string> RampCase()
    {
        var lines = new List<string>();
        foreach (var (title, setup) in new[] { ("send at the full limit from 0:00", After with { Ramp = "burst" }),
                                               ("start at the quiet rate, +1 step a minute", After with { Ramp = "stepped" }) })
        {
            var r = Simulate(setup);
            lines.Add($"  {title,-42} ramp 429s {r.Ramp429,3}   retries {r.Retries,3}   p95 {Secs(r.P95()),7}");
        }
        return lines;
    }

    public static readonly (string Title, Setup Setup)[] CacheRows =
    [
        ("no prompt cache", After with { Route = false }),
        ("80% cache hits, our bucket counts every token", After with { Route = false, Cache = "uncounted" }),
        ("80% cache hits, our bucket counts as Anthropic", After with { Route = false, Cache = "uncounted", CacheAware = true }),
        ("80% cache hits, cached tokens count (OpenAI)", After with { Route = false, Cache = "counted", CacheAware = true }),
    ];

    public static List<string> CacheCase()
    {
        var lines = new List<string> { $"  {"",-47} {"calls/min",9} {"p95",8} {"$/ticket",8}" };
        foreach (var (title, setup) in CacheRows)
        {
            var r = Simulate(setup);
            lines.Add($"  {title,-47} {Tenths(r.BusiestTen, 10),9} {Secs(r.P95()),8} {Dollars(r.CostPerTicket()),8}");
        }
        return lines;
    }

    public static List<string> SpendCase()
    {
        var lines = new List<string>();
        foreach (var (title, setup) in new[] { ("retry it like any 429", After with { SpendCapAt = SpendCap }),
                                               ("never retry it: stop, call a person", After with { SpendCapAt = SpendCap, StopOnCap = true }) })
        {
            var r = Simulate(setup);
            lines.Add($"  {title,-36} retries after the cap {r.RetriesAfterCap,3}   failed {r.FailedCount(),3}   " +
                      $"waiting for a person {r.WaitingCount(),3}");
        }
        return lines;
    }

    public static List<string> Compound()
    {
        var lines = new List<string>();
        for (var n = 1; n <= 10; n++)
        {
            var once = (long)((BigInteger.Pow(95, n) * 200 + BigInteger.Pow(100, n)) / (2 * BigInteger.Pow(100, n)));
            var retried = (long)((BigInteger.Pow(9_975, n) * 2_000 + BigInteger.Pow(10_000, n)) / (2 * BigInteger.Pow(10_000, n)));
            lines.Add($"  {n,2} step{(n > 1 ? "s" : " ")}  {once / 100}.{once % 100:00}  {new string('█', (int)(once / 5)),-19}" +
                      $"  one retry a step: {retried / 1000}.{retried % 1000:000}");
        }
        return lines;
    }

    public static List<string> Report()
    {
        var o = new List<string> { "Sale day: 400 tickets in an hour (simulated time, the same numbers every run)", "",
            $"  provider (simulated, per model class): smart {Smart.Rpm} RPM, {Smart.Itpm:N0} ITPM, {Smart.Otpm:N0} OTPM; " +
            $"fast {Fast.Rpm} RPM, {Fast.Itpm:N0} ITPM, {Fast.Otpm:N0} OTPM",
            $"  340 customers (4 in 10 in the first ten minutes), and {Chatty}, who sends 60 tickets in one minute",
            "  a deploy restarts the workers at 19:00 (back at 19:30); from 30:00 to 31:30 the provider is overloaded",
            "  for everyone (529, half the smart calls). Failed and unanswered tickets count as no reply in the p95.", "" };
        o.AddRange(Table());
        Result before = Simulate(Rows[0].Setup), after = Simulate(After);
        o.AddRange(["", $"  most tickets in flight at once: before {before.PeakInFlight}, with the queue {Workers}",
            $"  model calls per answered ticket: before {Tenths(before.Calls, before.Answered().Count)}, " +
            $"after {Tenths(after.Calls, after.Answered().Count)}",
            $"  before: {BudgetLine(before)}", $"  after:  {BudgetLine(after)}", "",
            "== a ramp limit: the same day, after a quiet night (10 requests a minute)"]);
        o.AddRange(RampCase());
        o.AddRange(["", "== prompt caching: every ticket through the supervisor, so the input-token limit binds",
            "   (calls/min: smart calls the provider took, busiest ten minutes)"]);
        o.AddRange(CacheCase());
        o.AddRange(["", $"== a spend cap: the organisation's limit for the day ({Dollars(SpendCap)}) is reached; " +
                        "the 429 has no retry-after"]);
        o.AddRange(SpendCase());
        o.AddRange(["", "== compound reliability: every step works 95% of the time"]);
        o.AddRange(Compound());
        return o;
    }


    static readonly string[] LocalTickets = ["Where is order 2718?", "Order 3141 arrived cracked, can I get a refund?",
        "How many days do I have to send something back?", "Do you ship the linen throw to Canada?"];
    const string LocalSystem = "You are the support agent for Ladle & Loom, a homeware shop. Answer in one short sentence.";
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };

    static void Ask(string text)
    {
        var body = new JsonObject
        {
            ["model"] = RealModel.Model, ["temperature"] = 0, ["max_tokens"] = 60,
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "system", ["content"] = LocalSystem },
                                         new JsonObject { ["role"] = "user", ["content"] = text }),
        };
        using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = Http.PostAsync($"{RealModel.BaseUrl}/chat/completions", content).GetAwaiter().GetResult();
        response.EnsureSuccessStatusCode();
    }

    public static void LocalRun(int count = 20, int[]? levels = null)
    {
        if (RealModel.Available() is { Length: > 0 } problem) { Console.WriteLine(problem); return; }
        Console.WriteLine($"17.3 --local · {count} tickets at once on {RealModel.Model} (local, real timings; yours will differ)");
        Ask(LocalTickets[0]);
        foreach (var level in levels ?? [1, 2, 4])
        {
            var clock = Stopwatch.StartNew();
            var times = new long[count];
            var gate = new SemaphoreSlim(level);
            var lockOut = new object();
            var tasks = Enumerable.Range(0, count).Select(i => Task.Run(async () =>
            {
                await gate.WaitAsync();
                try
                {
                    Ask(LocalTickets[i % LocalTickets.Length]);
                    times[i] = clock.ElapsedMilliseconds;
                    lock (lockOut) Console.WriteLine($"  concurrency {level}  T{i + 1:00}  replied at {Secs(times[i])}");
                }
                finally { gate.Release(); }
            })).ToArray();
            Task.WaitAll(tasks);
            var sorted = times.Order().ToArray();
            var total = sorted[^1];
            Console.WriteLine($"== concurrency {level}: {count} tickets in {Secs(total)}, {Tenths(count * Minute, total)} a minute, " +
                              $"p95 {Secs(sorted[(95 * count + 99) / 100 - 1])}");
        }
    }
}
