
namespace Evals;

public sealed record Step(string Tool, Dictionary<string, object?> Input, string Output);
