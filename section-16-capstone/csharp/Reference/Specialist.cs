using System.Text.RegularExpressions;

namespace LadleLoom.Reference;

public sealed class Specialist : ISpecialistBuild
{
    static readonly Regex Refund = new(@"\b(?:refund|money back|cracked|broken|damaged|chipped|smashed)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly string[] RefundTools = ["lookup_order", "request_refund", "search_help"];

    public string Pick(IReadOnlyList<string> conversation) => conversation.Any(Refund.IsMatch) ? "refunds" : "general";

    public List<string> ToolsFor(string agent, IReadOnlyList<string> tools) =>
        agent == "refunds" ? [.. tools.Where(RefundTools.Contains)] : [.. tools.Where(t => t != "request_refund")];

    public string PromptFor(string agent, string basePrompt) => agent == "refunds"
        ? $"{basePrompt}\n\nYou are the refunds specialist. Look the order up, check it arrived damaged, and ask for " +
          "the refund. Anything else goes to a person."
        : $"{basePrompt}\n\nYou answer questions about orders, delivery and the shop's policies. You can't refund: if the " +
          "customer wants a refund, hand the ticket off and say a person will follow up.";
}
