
using System.Collections;
using System.Globalization;
using System.Text;

namespace Evals;

public static class Py
{
    public static string Repr(object? v) => v switch
    {
        null => "None",
        string s => $"'{s}'",
        bool b => b ? "True" : "False",
        IEnumerable e => "[" + string.Join(", ", e.Cast<object?>().Select(Repr)) + "]",
        _ => Convert.ToString(v, CultureInfo.InvariantCulture) ?? "",
    };

    public static string Dumps(object? v) => v switch
    {
        null => "null",
        string s => Quote(s),
        bool b => b ? "true" : "false",
        IDictionary<string, object?> d => "{" + string.Join(", ", d.Select(kv => $"{Quote(kv.Key)}: {Dumps(kv.Value)}")) + "}",
        IEnumerable e => "[" + string.Join(", ", e.Cast<object?>().Select(Dumps)) + "]",
        double x => x.ToString("R", CultureInfo.InvariantCulture),
        _ => Convert.ToString(v, CultureInfo.InvariantCulture) ?? "",
    };

    static string Quote(string s)
    {
        var sb = new StringBuilder("\"");
        foreach (var c in s)
            sb.Append(c switch { '"' => "\\\"", '\\' => "\\\\", '\n' => "\\n", '\r' => "\\r", '\t' => "\\t", _ => c.ToString() });
        return sb.Append('"').ToString();
    }
}
