namespace LadleLoom.Upgrades;

public sealed class McpTools : IMcpToolsBuild
{
    public const string NotBuilt = "Upgrade 4 (MCP) is not built yet. guide/upgrade-4-mcp.md says how; " +
                                   "DESK_BUILD=reference runs the finished one.";

    public Obj Annotations(string tool) => throw new NotImplementedException(NotBuilt);

    public Task<(string Text, bool IsError)> Call(Desk desk, McpSession session, string token, string tool, Obj args, long now) =>
        throw new NotImplementedException(NotBuilt);
}
