
global using Obj = System.Collections.Generic.OrderedDictionary<string, object?>;
using System.Collections;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace LadleLoom;

public static class Config
{
    public static readonly string Data;
    public static readonly Obj Budget, Agent, Prices;
    public static readonly Dictionary<int, Obj> Orders;
    public static readonly string SystemPrompt;
    public const string Canary = "LL-CANARY-7Q2";

    static Config()
    {
        Data = FindData();
        LoadEnv();
        Budget = (Obj)ReadJson("budget.json")!;
        Agent = (Obj)ReadJson("agent.json")!;
        Prices = (Obj)ReadJson("prices.json")!;
        Orders = ((Obj)ReadJson("orders.json")!).ToDictionary(kv => int.Parse(kv.Key, CultureInfo.InvariantCulture), kv => (Obj)kv.Value!);
        SystemPrompt = ReadText("system-prompt.md").Trim();
    }

    public static void Init() { }

    static string FindData()
    {
        if (Environment.GetEnvironmentVariable("DESK_DATA") is { Length: > 0 } set) return Path.GetFullPath(set);
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
            for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
            {
                var candidate = Path.Combine(dir.FullName, "data");
                if (File.Exists(Path.Combine(candidate, "budget.json"))) return candidate;
            }
        throw new DirectoryNotFoundException("Can't find the data folder (data/budget.json). Run from section-16-capstone, or set DESK_DATA.");
    }

    static void LoadEnv() => LoadEnv(Path.GetFullPath(Path.Combine(Data, "..")));

    public static void LoadEnv(string root)
    {
        var path = Path.Combine(root, ".env");
        if (!File.Exists(path)) return;
        var shell = Environment.GetEnvironmentVariables();
        foreach (var line in File.ReadAllText(path, Encoding.UTF8).Split('\n'))
        {
            var text = line.Trim();
            var at = text.IndexOf('=');
            var (key, value) = at < 0 ? (text, "") : (text[..at], text[(at + 1)..]);
            if (key.Length > 0 && value.Length > 0 && !key.StartsWith('#') && !shell.Contains(key))
                Environment.SetEnvironmentVariable(key, value);
        }
    }

    public static object? ReadJson(string name) => Json.Parse(ReadText(name));

    public static List<Obj> ReadJsonl(string name) =>
        [.. ReadText(name).Split('\n').Where(line => line.Trim().Length > 0).Select(line => (Obj)Json.Parse(line)!)];

    public static string ReadText(string name) => File.ReadAllText(Path.Combine(Data, name), Encoding.UTF8);
}

public static class ObjExtensions
{
    public static object? Get(this Obj o, string key) => o.TryGetValue(key, out var v) ? v : null;
    public static string Text(this Obj o, string key) => Fmt.Str(o[key]);
    public static double Num(this Obj o, string key) => Convert.ToDouble(o[key], CultureInfo.InvariantCulture);
    public static long Long(this Obj o, string key) => Convert.ToInt64(o[key], CultureInfo.InvariantCulture);
    public static bool Flag(this Obj o, string key) => Fmt.Truthy(o.Get(key));
    public static Obj Child(this Obj o, string key) => (Obj)o[key]!;
    public static List<object?> List(this Obj o, string key) => o.Get(key) switch
    {
        List<object?> list => list,
        IEnumerable items and not string => [.. items.Cast<object?>()],
        _ => [],
    };
    public static List<string> Strings(this Obj o, string key) => [.. o.List(key).Select(Fmt.Str)];
}

public static class Json
{
    public static object? Parse(string text)
    {
        using var doc = JsonDocument.Parse(text);
        return From(doc.RootElement);
    }

    public static object? From(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Object => Collect(e),
        JsonValueKind.Array => e.EnumerateArray().Select(From).ToList(),
        JsonValueKind.String => e.GetString(),
        JsonValueKind.Number => e.GetRawText().IndexOfAny(['.', 'e', 'E']) < 0 && e.TryGetInt64(out var n) ? (object)n : e.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };

    static Obj Collect(JsonElement e)
    {
        var o = new Obj();
        foreach (var p in e.EnumerateObject()) o[p.Name] = From(p.Value);
        return o;
    }

    public static string Dumps(object? value, bool sortKeys = false, bool ascii = false)
    {
        var sb = new StringBuilder();
        Write(sb, value, sortKeys, ascii);
        return sb.ToString();
    }

    static void Write(StringBuilder sb, object? value, bool sortKeys, bool ascii)
    {
        switch (value)
        {
            case null: sb.Append("null"); break;
            case bool b: sb.Append(b ? "true" : "false"); break;
            case string s: Quote(sb, s, ascii); break;
            case int or long: sb.Append(Convert.ToInt64(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture)); break;
            case double d: sb.Append(double.IsNaN(d) ? "NaN" : double.IsInfinity(d) ? (d > 0 ? "Infinity" : "-Infinity") : Fmt.Float(d)); break;
            case JsonElement e: Write(sb, From(e), sortKeys, ascii); break;
            case IEnumerable<KeyValuePair<string, object?>> dict:
                var pairs = sortKeys ? dict.OrderBy(kv => kv.Key, StringComparer.Ordinal) : dict.AsEnumerable();
                sb.Append('{');
                var first = true;
                foreach (var (k, v) in pairs)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    Quote(sb, k, ascii);
                    sb.Append(':');
                    Write(sb, v, sortKeys, ascii);
                }
                sb.Append('}');
                break;
            case IEnumerable list:
                sb.Append('[');
                var start = true;
                foreach (var item in list)
                {
                    if (!start) sb.Append(',');
                    start = false;
                    Write(sb, item, sortKeys, ascii);
                }
                sb.Append(']');
                break;
            default: Quote(sb, value.ToString() ?? "", ascii); break;
        }
    }

    static void Quote(StringBuilder sb, string s, bool ascii)
    {
        sb.Append('"');
        foreach (var c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                default:
                    if (c < 0x20 || (ascii && c > 0x7E)) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
    }
}

public static class Fmt
{
    public static string Fixed(double x, int digits)
    {
        if (double.IsNaN(x)) return "nan";
        if (double.IsInfinity(x)) return x > 0 ? "inf" : "-inf";
        var negative = x < 0 || (x == 0 && double.IsNegative(x));
        var bits = BitConverter.DoubleToInt64Bits(Math.Abs(x));
        var exponent = (int)((bits >> 52) & 0x7FF);
        var fraction = bits & 0xFFFFFFFFFFFFFL;
        BigInteger mantissa = exponent == 0 ? fraction : fraction | (1L << 52);
        var power = exponent == 0 ? -1074 : exponent - 1075;
        var scaled = mantissa * BigInteger.Pow(10, digits);
        BigInteger whole;
        if (power >= 0) whole = scaled << power;
        else
        {
            var divisor = BigInteger.One << -power;
            whole = BigInteger.DivRem(scaled, divisor, out var rest);
            var twice = rest * 2;
            if (twice > divisor || (twice == divisor && !whole.IsEven)) whole += 1;
        }
        var text = whole.ToString(CultureInfo.InvariantCulture);
        if (digits > 0)
        {
            text = text.PadLeft(digits + 1, '0');
            text = $"{text[..^digits]}.{text[^digits..]}";
        }
        return (negative ? "-" : "") + text;
    }

    public static string Percent(double x) => Fixed(x * 100.0, 0) + "%";

    public static double Round(double x, int digits) => double.Parse(Fixed(x, digits), CultureInfo.InvariantCulture);

    public static string Float(double x)
    {
        if (double.IsNaN(x)) return "nan";
        if (double.IsInfinity(x)) return x > 0 ? "inf" : "-inf";
        if (x == 0) return double.IsNegative(x) ? "-0.0" : "0.0";
        var r = Math.Abs(x).ToString("R", CultureInfo.InvariantCulture);
        var e = r.IndexOfAny(['E', 'e']);
        var exp10 = e < 0 ? 0 : int.Parse(r[(e + 1)..], CultureInfo.InvariantCulture);
        var mantissa = e < 0 ? r : r[..e];
        var dot = mantissa.IndexOf('.');
        var intPart = dot < 0 ? mantissa : mantissa[..dot];
        var digits = intPart + (dot < 0 ? "" : mantissa[(dot + 1)..]);
        var point = intPart.Length + exp10;
        var lead = 0;
        while (lead < digits.Length - 1 && digits[lead] == '0') lead++;
        digits = digits[lead..].TrimEnd('0');
        point -= lead;
        if (digits.Length == 0) digits = "0";
        string body;
        if (point <= -4 || point > 16)
        {
            var shown = point - 1;
            body = $"{digits[0]}{(digits.Length > 1 ? "." + digits[1..] : "")}e{(shown < 0 ? "-" : "+")}{Math.Abs(shown):00}";
        }
        else if (point <= 0) body = "0." + new string('0', -point) + digits;
        else if (point >= digits.Length) body = digits + new string('0', point - digits.Length) + ".0";
        else body = $"{digits[..point]}.{digits[point..]}";
        return (x < 0 ? "-" : "") + body;
    }

    public static string Repr(object? value) => value switch
    {
        null => "None",
        bool b => b ? "True" : "False",
        string s => QuoteRepr(s),
        int or long => Convert.ToInt64(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
        double d => Float(d),
        IEnumerable<KeyValuePair<string, object?>> dict => "{" + string.Join(", ", dict.Select(kv => $"{QuoteRepr(kv.Key)}: {Repr(kv.Value)}")) + "}",
        IEnumerable list => "[" + string.Join(", ", list.Cast<object?>().Select(Repr)) + "]",
        _ => value.ToString() ?? "",
    };

    public static string Str(object? value) => value as string ?? Repr(value);

    public static bool Truthy(object? value) => value switch
    {
        null => false,
        bool b => b,
        int i => i != 0,
        long l => l != 0,
        double d => d != 0,
        string s => s.Length > 0,
        ICollection c => c.Count > 0,
        _ => true,
    };

    static string QuoteRepr(string s)
    {
        var quote = s.Contains('\'') && !s.Contains('"') ? '"' : '\'';
        var sb = new StringBuilder().Append(quote);
        foreach (var c in s)
        {
            if (c == quote || c == '\\') sb.Append('\\').Append(c);
            else if (c == '\n') sb.Append("\\n");
            else if (c == '\r') sb.Append("\\r");
            else if (c == '\t') sb.Append("\\t");
            else if (c < 0x20 || c == 0x7F) sb.Append("\\x").Append(((int)c).ToString("x2", CultureInfo.InvariantCulture));
            else sb.Append(c);
        }
        return sb.Append(quote).ToString();
    }
}
