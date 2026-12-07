namespace LadleLoom.Reference;

public sealed class McpTools : IMcpToolsBuild
{
    static readonly string[] ReadOnly = ["lookup_order", "track_order", "search_help", "load_skill"];

    public Obj Annotations(string tool) => ReadOnly.Contains(tool)
        ? new Obj { ["readOnlyHint"] = true, ["openWorldHint"] = false }
        : new Obj { ["readOnlyHint"] = false, ["destructiveHint"] = false, ["idempotentHint"] = true, ["openWorldHint"] = false };

    public async Task<(string Text, bool IsError)> Call(Desk desk, McpSession session, string token, string tool, Obj args, long now)
    {
        var (claims, problem) = desk.Verifier.Verify(token, now);
        if (claims is null || !claims.Scopes.Contains("orders:read"))
            return ($"Sign in again: {(problem.Length > 0 ? problem : "not a customer token")}.", true);
        if (session.Customer != claims.Subject)
        {
            session.Customer = claims.Subject;
            session.RunId = desk.Store.NewRun(claims.Subject, "MCP session", now);
            session.Toolbox = desk.NewToolbox(claims.Subject, session.RunId, now);
        }
        var toolbox = session.Toolbox!;
        var (text, isError) = await toolbox.Call(tool, args);
        desk.Audit.Append(desk.AgentId, claims.Subject, session.RunId,
            [new Obj { ["type"] = "mcp", ["tool"] = tool, ["customer"] = claims.Subject }, .. toolbox.Events], now);
        toolbox.Events.Clear();
        return (text, isError);
    }
}
