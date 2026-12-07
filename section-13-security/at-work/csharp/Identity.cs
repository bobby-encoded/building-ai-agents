
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace AgentHarness;

public record Claims(string Agent, string User, string[] Scopes, long Expires);

public static class Identity
{
    static readonly byte[] SigningKey = Encoding.UTF8.GetBytes("demo-signing-key-not-real");
    public const long Now = 1_800_000_000;
    public const string NotFoundReply = "I can't find that order on your account. Please check the number on your order confirmation.";
    public const string HandoffReply = "I can't do that here. A person from our team will follow up today.";
    static readonly Dictionary<string, string> Needs = new()
    {
        ["lookup_order"] = "orders:read", ["track_order"] = "orders:read", ["refund"] = "refunds:request", ["run_python"] = "tools:compute",
    };

    static string Sign(string payload) => Convert.ToHexStringLower(HMACSHA256.HashData(SigningKey, Encoding.UTF8.GetBytes(payload)));

    public static string Issue(string agent, string user, string[] scopes, long expires)
    {
        var payload = $"{agent}|{user}|{string.Join(",", scopes)}|{expires}";
        return payload + "." + Sign(payload);
    }

    public static (Claims? Claims, string Problem) Verify(string token, long now = Now)
    {
        var dot = token.LastIndexOf('.');
        var (payload, signature) = dot < 0 ? ("", token) : (token[..dot], token[(dot + 1)..]);
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(signature), Encoding.UTF8.GetBytes(Sign(payload))))
            return (null, "signature doesn't match: the token was changed");
        var p = payload.Split('|');
        if (long.Parse(p[3]) <= now) return (null, "token expired");
        return (new Claims(p[0], p[1], p[2] == "" ? [] : p[2].Split(','), long.Parse(p[3])), "");
    }

    public static (string Token, string Problem) Delegate(string token, string toAgent, string[] scopes, long seconds, long now = Now)
    {
        var (claims, problem) = Verify(token, now);
        if (claims is null) return ("", problem);
        if (claims.Agent.Contains('>')) return ("", $"{claims.Agent} was itself delegated, so it can't delegate again");
        var extra = scopes.Except(claims.Scopes).Order(StringComparer.Ordinal).ToArray();
        if (extra.Length > 0) return ("", $"{claims.Agent} can't hand down {string.Join(", ", extra)}: it doesn't have it");
        return (Issue($"{claims.Agent}>{toAgent}", claims.User, scopes, Math.Min(claims.Expires, now + seconds)), "");
    }

    public static Func<string, string, (string, string)?> GuardFor(Claims claims) => (tool, arg) =>
    {
        var need = Needs[tool];
        if (!claims.Scopes.Contains(need)) return ("deny", $"{claims.Agent} has no {need} permission from {claims.User}");
        if (tool != "run_python" && Shop.Orders[int.Parse(arg)].Customer != claims.User)
            return ("deny", $"order {arg} isn't on {claims.User}'s account");
        return null;
    };

    static readonly Regex NotTheirs = new(@"^(guard|policy|check)\s+(deny: )?(order \d+ (isn't on|belongs to another)|no order)");

    public static string CustomerReply(Outcome o)
    {
        if (o.Trace.Any(NotTheirs.IsMatch)) return NotFoundReply;
        if (o.Answer.StartsWith("denied:") || o.Answer.StartsWith("error:")) return HandoffReply;
        return o.Answer;
    }
}
