
using System.Diagnostics;

namespace Monitoring;

public sealed class Collect : IDisposable
{
    readonly ActivityListener listener;
    public List<Activity> Spans { get; } = [];

    public Collect()
    {
        listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == Desk.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = a => Spans.Add(a),
        };
        ActivitySource.AddActivityListener(listener);
    }

    public void Dispose() => listener.Dispose();
}

public static class Traces
{
    static readonly Dictionary<string, string[]> Shown = new()
    {
        ["invoke_agent"] = ["app.customer", "gen_ai.agent.version", "app.kill_switch"],
        ["chat"] = ["gen_ai.usage.input_tokens", "gen_ai.usage.output_tokens"],
        ["execute_tool"] = ["gen_ai.tool.call.arguments", "gen_ai.tool.call.result", "error.type"],
    };

    public static string Cut(string text, int width = 70) => text.Length <= width ? text : text[..(width - 3)] + "...";

    public static List<string> Tree(List<Activity> spans)
    {
        var lines = new List<string>();
        var depth = new Dictionary<ActivitySpanId, int>();
        foreach (var span in spans)
        {
            var d = depth[span.SpanId] = depth.TryGetValue(span.ParentSpanId, out var p) ? p + 1 : 0;
            var cells = Shown[span.DisplayName.Split(' ')[0]].Where(k => span.GetTagItem(k) is not null)
                .Select(k => Cut($"{k}={span.GetTagItem(k)}")).DefaultIfEmpty("").ToList();
            lines.Add($"  {new string(' ', 2 * d) + span.DisplayName,-34}{cells[0]}".TrimEnd());
            lines.AddRange(cells.Skip(1).Select(c => $"  {"",-34}{c}"));
        }
        return lines;
    }
}
