
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LadleLoom;

public sealed record Claims(string Subject, IReadOnlyList<string> Scopes, long Expires);

public static class Identity
{
    public const string Audience = "ladle-loom-desk";
    public static readonly string[] CustomerScopes = ["orders:read", "refunds:request"];
    public static readonly string[] ApproverScopes = ["refunds:approve"];

    public static string B64(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] Unb64(string text)
    {
        var padded = text.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(padded + new string('=', (4 - padded.Length % 4) % 4));
    }

    public static int Run(string[] args)
    {
        if (args.Length == 2 && args[0] == "keygen")
        {
            Directory.CreateDirectory(args[1]);
            var idp = new IdentityProvider();
            var (privatePath, publicPath) = (Path.Combine(args[1], "idp-private.pem"), Path.Combine(args[1], "idp-public.pem"));
            File.WriteAllText(privatePath, idp.PrivatePem());
            File.WriteAllText(publicPath, idp.PublicPem());
            Console.WriteLine($"wrote {privatePath} (keep it out of the desk) and {publicPath}");
            return 0;
        }
        if (args.Length == 4 && args[0] == "token")
        {
            var idp = new IdentityProvider(File.ReadAllText(args[1]));
            var scopes = args[3] == "approver" ? ApproverScopes : CustomerScopes;
            Console.WriteLine(idp.Issue(args[2], scopes, DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 15 * 60));
            return 0;
        }
        Console.WriteLine("usage: dotnet run -- identity keygen DIR | dotnet run -- identity token PRIVATE_PEM NAME customer|approver");
        return 2;
    }
}

public sealed class IdentityProvider
{
    readonly ECDsa key;

    public IdentityProvider(string? privatePem = null)
    {
        key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        if (privatePem is not null) key.ImportFromPem(privatePem);
    }

    public string PublicPem() => key.ExportSubjectPublicKeyInfoPem() + "\n";

    public string PrivatePem() => key.ExportPkcs8PrivateKeyPem() + "\n";

    public string Issue(string subject, IEnumerable<string> scopes, long expires, string audience = Identity.Audience)
    {
        var header = Identity.B64(Encoding.UTF8.GetBytes(Json.Dumps(new Obj { ["alg"] = "ES256", ["typ"] = "JWT" }, ascii: true)));
        var payload = Identity.B64(Encoding.UTF8.GetBytes(Json.Dumps(new Obj
        {
            ["sub"] = subject, ["scope"] = string.Join(" ", scopes), ["aud"] = audience, ["exp"] = expires,
        }, ascii: true)));
        var signature = key.SignData(Encoding.ASCII.GetBytes($"{header}.{payload}"), HashAlgorithmName.SHA256);
        return $"{header}.{payload}.{Identity.B64(signature)}";
    }
}

public sealed class Verifier
{
    readonly ECDsa publicKey;

    public Verifier(string publicPem)
    {
        publicKey = ECDsa.Create();
        publicKey.ImportFromPem(publicPem);
    }

    public (Claims? Claims, string Problem) Verify(string token, long now, string audience = Identity.Audience)
    {
        Obj body;
        try
        {
            var parts = token.Split('.');
            if (parts.Length != 3) return (null, "malformed token");
            var raw = Identity.Unb64(parts[2]);
            if (raw.Length != 64 || Json.Parse(Encoding.UTF8.GetString(Identity.Unb64(parts[0]))) is not Obj header
                || header.Get("alg") as string != "ES256")
                return (null, "not an ES256 token");
            if (!publicKey.VerifyData(Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), raw, HashAlgorithmName.SHA256))
                return (null, "bad signature");
            if (Json.Parse(Encoding.UTF8.GetString(Identity.Unb64(parts[1]))) is not Obj parsed) return (null, "malformed token");
            body = parsed;
        }
        catch (Exception e) when (e is FormatException or JsonException or ArgumentException or CryptographicException)
        {
            return (null, "malformed token");
        }
        if (body.Get("aud") as string != audience) return (null, "token is for another service");
        if (body.Get("exp") is not long expires || expires <= now) return (null, "token expired");
        var scopes = Fmt.Str(body.Get("scope") ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return (new Claims(Fmt.Str(body.Get("sub") ?? ""), scopes, expires), "");
    }
}
