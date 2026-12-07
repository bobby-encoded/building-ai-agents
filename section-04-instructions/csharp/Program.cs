
using AgentLoop;

Console.OutputEncoding = System.Text.Encoding.UTF8;

if (args.Contains("--test")) return InstructionsTests.RunAll();
if (args.Contains("--local")) return await PromptTickets.Measure();
SystemPrompt.Show(Shop.Tools.Select(t => t.Name).ToList());
return 0;
