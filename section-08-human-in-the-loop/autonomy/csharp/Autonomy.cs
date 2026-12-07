
using System.Text.Json.Nodes;
using AgentLoop;

namespace AutonomyLevels;

public static class Autonomy
{
    public static readonly Dictionary<string, (string Level, double Limit)> Agents = new() { ["refund-desk"] = ("approve", 50.00) };
    public const string Ticket = "Order 3141 arrived cracked, refund please";

    public static Func<string, JsonObject, bool> Guard(string level, double limit, Func<string, JsonObject, bool> person, List<string> drafts) =>
        (tool, args) =>
        {
            var amount = (double)args["amount"]!;
            if (level == "suggest")
            {
                drafts.Add($"{tool} order={(int)args["order_id"]!} amount={amount:F2}");
                return false;
            }
            if (level == "act" && amount <= limit) return true;
            return person(tool, args);
        };

    public static async Task<(string Who, string Money, string Reply)> RunTicket(string level, double limit)
    {
        Shop.AuditLog.Clear();
        var (asked, drafts) = (new List<string>(), new List<string>());
        bool Person(string tool, JsonObject args) { asked.Add(tool); return true; }
        var reply = await Loop.Run(new ScriptedModel(), Ticket, Shop.Tools, Guard(level, limit, Person, drafts), log: _ => { });
        var who = drafts.Count > 0 ? "drafted for a person" : asked.Count > 0 ? "a person said yes" : "the agent, on its own";
        return (who, Shop.AuditLog.Count > 0 ? Shop.AuditLog[0] : "no refund", reply);
    }
}
