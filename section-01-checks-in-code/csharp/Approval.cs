
using System.Text.Json.Nodes;

namespace AgentLoop;

public static class Approval
{
    public static bool Approve(string name, JsonObject args, Func<string, string?>? env = null, bool? interactive = null,
        Func<string, string?>? ask = null, Action<string>? say = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        say ??= Console.WriteLine;
        var shown = $"{name} {args.ToJsonString()}";
        if (env("AUTO_APPROVE") == "1")
        {
            say($"  ✓ approved  {shown} (AUTO_APPROVE=1)");
            return true;
        }
        if (!(interactive ?? !Console.IsInputRedirected))
        {
            say($"  ✗ refused   {shown} (no one at a terminal to approve it)");
            return false;
        }
        ask ??= question => { Console.Write(question); return Console.ReadLine(); };
        return ask($"  Approve {shown}? [y/N] ")?.Trim().Equals("y", StringComparison.OrdinalIgnoreCase) ?? false;
    }
}
