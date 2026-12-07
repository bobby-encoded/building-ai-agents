
namespace LadleLoom;

public static class Wiring
{
    public static string PublicKey(string value) =>
        value.TrimStart().StartsWith("-----BEGIN", StringComparison.Ordinal) ? value : File.ReadAllText(value);

    public static (Desk Desk, IdentityProvider? Idp) OpenDesk(string db = ":memory:", string? model = null)
    {
        var publicPem = Environment.GetEnvironmentVariable("DESK_IDP_PUBLIC_KEY") is { Length: > 0 } p ? p : null;
        if (Environment.GetEnvironmentVariable("DESK_REQUIRE_TOKEN") == "1")
        {
            var missing = new[] { "DESK_IDP_PUBLIC_KEY", "DESK_AUDIT_KEY" }.Where(k => string.IsNullOrEmpty(Environment.GetEnvironmentVariable(k))).ToList();
            if (missing.Count > 0)
                throw new DeskExit($"{string.Join(", ", missing)} not set. A deployed desk trusts only your identity provider's " +
                                   "public key and keeps its own audit key (see the Deploy part of the README).");
            if ((model ?? Environment.GetEnvironmentVariable("DESK_MODEL")) is not ("claude" or "local"))
                throw new DeskExit("DESK_MODEL isn't claude or local. A deployed desk never runs on the scripted test model " +
                                   "(see the Deploy part of the README).");
        }
        var idp = publicPem is null ? new IdentityProvider() : null;
        var verifier = new Verifier(publicPem is null ? idp!.PublicPem() : PublicKey(publicPem));
        return (new Desk(new Store(db), verifier, ModelSetup.Make(model)), idp);
    }

    public static string? StandInLogin(IdentityProvider idp, string name, string role, long now)
    {
        if (role == "approver")
        {
            var staff = ((Obj)Config.ReadJson("staff.json")!).Strings("approvers");
            return staff.Contains(name) ? idp.Issue(name, Identity.ApproverScopes, now + 15 * 60) : null;
        }
        return idp.Issue(name, Identity.CustomerScopes, now + 15 * 60);
    }
}
