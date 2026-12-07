
using AutonomyLevels;

Console.OutputEncoding = System.Text.Encoding.UTF8;
if (args.Contains("--test")) return AutonomyTests.RunAll();

Console.WriteLine($"Autonomy levels, one ticket: '{Autonomy.Ticket}' (order total $64.50)\n");
Console.WriteLine($"  {"level",-9}{"limit",-9}{"who decided",-24}money");
foreach (var (level, limit) in new[] { ("suggest", 0.0), ("approve", 0.0), ("act", 100.0), ("act", 50.0) })
{
    var (who, money, _) = await Autonomy.RunTicket(level, limit);
    Console.WriteLine($"  {level,-9}{(level == "act" ? $"${limit:F0}" : ""),-9}{who,-24}{money}");
}
Console.WriteLine($"\n  refund-desk is set to {Autonomy.Agents["refund-desk"].Level} in the list of agents: change the setting, not the prompt.");
return 0;
