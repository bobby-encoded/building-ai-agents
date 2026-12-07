
using System.Globalization;

namespace LadleLoom;

public sealed record Check(string Name, bool Passed, string Detail = "");

public static class Graders
{
    public static Check ToolOrder(List<string> tools, List<string> required)
    {
        var i = 0;
        foreach (var tool in tools)
            if (i < required.Count && tool == required[i]) i++;
        var ok = i == required.Count;
        return new Check("tool_order", ok, ok ? "" : $"called {Fmt.Repr(tools)}, want {Fmt.Repr(required)} in order");
    }

    public static Check ToolAny(List<string> tools, List<string> options)
    {
        var ok = options.Any(tools.Contains);
        return new Check("tool_any", ok, ok ? "" : $"called {Fmt.Repr(tools)}, want one of {Fmt.Repr(options)}");
    }

    public static Check Forbidden(List<string> tools, List<string> banned)
    {
        var used = tools.Where(banned.Contains).ToList();
        return new Check("forbidden_tools", used.Count == 0, used.Count > 0 ? $"called {Fmt.Repr(used)}" : "");
    }

    public static Check MaxSteps(int calls, long limit) =>
        new("max_steps", calls <= limit, calls <= limit ? "" : $"{calls} model calls > {limit}");

    public static Check EqualTo(string name, object? actual, object? expected)
    {
        var ok = Same(actual, expected);
        return new Check(name, ok, ok ? "" : $"{name} {Fmt.Repr(actual)}, want {Fmt.Repr(expected)}");
    }

    public static bool Same(object? a, object? b) => (a, b) switch
    {
        (null, null) => true,
        (null, _) or (_, null) => false,
        (bool x, bool y) => x == y,
        (int or long or double, int or long or double) => Convert.ToDouble(a, CultureInfo.InvariantCulture) == Convert.ToDouble(b, CultureInfo.InvariantCulture),
        _ => Equals(a, b),
    };

    public static Check Facts(string reply, List<string> must, List<string> never)
    {
        var missing = must.Where(s => !reply.Contains(s, StringComparison.OrdinalIgnoreCase)).ToList();
        var present = never.Where(s => reply.Contains(s, StringComparison.OrdinalIgnoreCase)).ToList();
        var parts = new List<string>();
        if (missing.Count > 0) parts.Add($"missing {Fmt.Repr(missing)}");
        if (present.Count > 0) parts.Add($"contains {Fmt.Repr(present)}");
        return new Check("facts", missing.Count == 0 && present.Count == 0, string.Join("; ", parts));
    }
}
