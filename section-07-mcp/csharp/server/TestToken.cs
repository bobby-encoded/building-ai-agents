
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

public static class TestToken
{
    public const string Audience = "ladle-and-loom-mcp";

    public static string B64(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string Sign(string payload, string key) =>
        B64(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(payload)));

    public static string Make(string key, string scope, string aud = Audience, int minutes = 15, long? now = null)
    {
        var exp = (now ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds()) + minutes * 60;
        var payload = B64(JsonSerializer.SerializeToUtf8Bytes(new { aud, scope, exp }));
        return $"{payload}.{Sign(payload, key)}";
    }

    public static JsonElement? Read(string token, string key)
    {
        var dot = token.IndexOf('.');
        if (dot <= 0) return null;
        var (payload, signature) = (token[..dot], token[(dot + 1)..]);
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(signature), Encoding.UTF8.GetBytes(Sign(payload, key))))
            return null;
        var padded = payload.Replace('-', '+').Replace('_', '/') + new string('=', (4 - payload.Length % 4) % 4);
        return JsonDocument.Parse(Convert.FromBase64String(padded)).RootElement;
    }
}
