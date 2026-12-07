using System.Diagnostics;
using System.Text.RegularExpressions;

namespace LadleLoom.Reference;

public sealed class Reliability : IReliabilityBuild
{
    static readonly Dictionary<string, string> Routes = new()
    {
        ["articles"] = "Searching the help articles", ["agent"] = "Working on your request",
    };

    static readonly Dictionary<string, string> Tools = new()
    {
        ["lookup_order"] = "Looking up your order",
        ["track_order"] = "Checking where your parcel is",
        ["request_refund"] = "Asking a person to approve the refund",
        ["search_help"] = "Searching the help articles",
        ["load_skill"] = "Reading the desk's notes on this",
        ["hand_off"] = "Passing this to a person",
    };

    static readonly Regex SentenceEnd = new(@"(?<=[.!?])\s+", RegexOptions.CultureInvariant);

    public string? Progress(Obj ev) => ev.Get("type") switch
    {
        "route" => Routes.GetValueOrDefault(ev.Get("route") as string ?? ""),
        "tool" => Tools.GetValueOrDefault(ev.Get("tool") as string ?? ""),
        "escalate" => "Checking the reply once more",
        _ => null,
    };

    public string Sse(string ev, Obj data) => $"event: {ev}\ndata: {Json.Dumps(data)}\n\n";

    public List<string> Sentences(string reply) => [.. SentenceEnd.Split(reply.Trim()).Where(s => s.Length > 0)];

    public ICircuitBreaker CircuitBreaker(int threshold = 3, double cooldown = 30.0, Func<double>? clock = null) =>
        new Breaker(threshold, cooldown, clock ?? (() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency));

    public IModel Fallback(IModel primary, IModel? backup, ICircuitBreaker breaker) => new FallbackModel(primary, backup, breaker);

    sealed class Breaker(int threshold, double cooldown, Func<double> clock) : ICircuitBreaker
    {
        public string State { get; private set; } = "closed";
        public int Failures { get; private set; }
        double openedAt;

        public bool Allow()
        {
            if (State == "open" && clock() - openedAt >= cooldown) State = "half-open";
            return State != "open";
        }

        public void Succeeded() => (State, Failures) = ("closed", 0);

        public void Failed()
        {
            Failures++;
            if (State == "half-open" || Failures >= threshold) (State, openedAt) = ("open", clock());
        }
    }

    sealed class FallbackModel(IModel primary, IModel? backup, ICircuitBreaker breaker) : IModel
    {
        public string Name => primary.Name;
        public bool Real => primary.Real;
        public ICircuitBreaker Breaker => breaker;

        public async Task<Step> Next(string system, List<Msg> messages, IReadOnlyList<ToolSpec> tools)
        {
            if (breaker.Allow())
            {
                try
                {
                    var step = await primary.Next(system, messages, tools);
                    breaker.Succeeded();
                    return step;
                }
                catch (ModelUnavailable)
                {
                    breaker.Failed();
                    if (backup is null) throw;
                }
            }
            if (backup is null) throw new ModelUnavailable("circuit open");
            return await backup.Next(system, messages, tools);
        }
    }
}
