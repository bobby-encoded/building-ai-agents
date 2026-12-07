using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace LadleLoom;

public static class McpDesk
{
    public static McpServerOptions Options(Desk desk, Func<string> token)
    {
        var build = Builds.McpTools();
        var session = new McpSession();

        async Task<string> Run(string tool, Obj args)
        {
            var (text, isError) = await build.Call(desk, session, token(), tool, args, desk.Now());
            if (isError) throw new McpException(text);
            return text;
        }

        McpServerTool Tool(string name, Delegate run)
        {
            var hints = build.Annotations(name);
            return McpServerTool.Create(run, new McpServerToolCreateOptions
            {
                Name = name, Description = Tools.Specs.First(s => s.Name == name).Description,
                ReadOnly = hints.Get("readOnlyHint") as bool?, Destructive = hints.Get("destructiveHint") as bool?,
                Idempotent = hints.Get("idempotentHint") as bool?, OpenWorld = hints.Get("openWorldHint") as bool?,
            });
        }

        const string Order = "The 4-digit order number.";
        var tools = new McpServerPrimitiveCollection<McpServerTool>
        {
            Tool("lookup_order", ([Description(Order)] int order_id) => Run("lookup_order", new Obj { ["order_id"] = (long)order_id })),
            Tool("track_order", ([Description(Order)] int order_id) => Run("track_order", new Obj { ["order_id"] = (long)order_id })),
            Tool("request_refund", ([Description(Order)] int order_id) => Run("request_refund", new Obj { ["order_id"] = (long)order_id })),
            Tool("search_help", ([Description("The customer's question, in a few words.")] string query) =>
                Run("search_help", new Obj { ["query"] = query })),
            Tool("load_skill", ([Description("linen-care or shipping-delays")] string name) => Run("load_skill", new Obj { ["name"] = name })),
        };
        return new McpServerOptions
        {
            ServerInfo = new() { Name = "ladle-and-loom-desk", Version = "1.0.0" },
            ServerInstructions = "Ladle & Loom's support desk tools, for one signed-in customer. A refund always waits for a person to approve it.",
            ToolCollection = tools,
        };
    }

    public static async Task<int> Serve()
    {
        var user = Environment.GetEnvironmentVariable("DESK_USER_TOKEN") ?? "";
        if (user.Length == 0)
            throw new DeskExit("DESK_USER_TOKEN isn't set: the MCP server acts for one signed-in customer (dotnet run -- identity token ... gives one).");
        var (desk, _) = Wiring.OpenDesk(Environment.GetEnvironmentVariable("DESK_DB") is { Length: > 0 } db ? db
            : Path.Combine(Directory.GetCurrentDirectory(), "desk.sqlite3"));
        Console.Error.WriteLine($"MCP server · {desk.AgentId} · tools for one customer, through the desk's tool layer");
        await using var server = McpServer.Create(new StdioServerTransport("ladle-and-loom-desk"), Options(desk, () => user));
        await server.RunAsync();
        return 0;
    }
}
