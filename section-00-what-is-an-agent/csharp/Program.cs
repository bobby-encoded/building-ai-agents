
using Anthropic;
using Anthropic.Models.Messages;

Console.OutputEncoding = System.Text.Encoding.UTF8;

const string DefaultModel = "claude-haiku-5-5";

LoadDotEnv(Path.Combine(FindRepoRoot(), ".env"));
var ok = true;

var runtime = Environment.Version;
if (runtime.Major >= 10)
{
    Console.WriteLine($"✓ .NET {runtime}");
}
else
{
    Console.WriteLine($"✗ .NET {runtime}: need 10 or newer");
    ok = false;
}

var sdkVersion = typeof(AnthropicClient).Assembly.GetName().Version;
Console.WriteLine($"✓ Anthropic SDK {sdkVersion}");

var hasKey = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY"));
Console.WriteLine(hasKey ? "✓ ANTHROPIC_API_KEY is set" : "• ANTHROPIC_API_KEY not set: offline mode");

if (args.Contains("--live"))
{
    if (!hasKey)
    {
        Console.WriteLine("✗ --live needs ANTHROPIC_API_KEY (put it in .env at the repo root)");
        return 1;
    }

    var model = Environment.GetEnvironmentVariable("CLAUDE_FAST_MODEL") is { Length: > 0 } m ? m : DefaultModel;
    var client = new AnthropicClient();
    Message message = await client.Messages.Create(new MessageCreateParams
    {
        Model = model,
        MaxTokens = 2_000,
        OutputConfig = new OutputConfig { Effort = Effort.Low },
        Messages = [new UserMessageParam { Content = "Reply with exactly: setup works" }],
    });
    var stop = message.StopReason?.Raw() ?? "end_turn";
    if (stop != "end_turn")
    {
        Console.WriteLine($"✗ the call stopped early (stop_reason: {stop}); raise max_tokens and try again");
        return 1;
    }
    var text = string.Join("", message.Content.Select(b => b.TryPickText(out TextBlock? t) ? t.Text : ""));
    Console.WriteLine($"✓ {message.Model.Raw()} replied: '{text}' "
        + $"({message.Usage.InputTokens} in / {message.Usage.OutputTokens} out tokens)");
}

Console.WriteLine(ok ? "Ready." : "Fix the ✗ lines above.");
return ok ? 0 : 1;

static void LoadDotEnv(string path)
{
    if (!File.Exists(path)) return;
    foreach (var raw in File.ReadAllLines(path))
    {
        var line = raw.Trim();
        if (line.Length == 0 || line.StartsWith('#') || !line.Contains('=')) continue;
        var (key, value) = (line[..line.IndexOf('=')], line[(line.IndexOf('=') + 1)..]);
        if (value.Length > 0 && Environment.GetEnvironmentVariable(key) is null)
            Environment.SetEnvironmentVariable(key, value);
    }
}

static string FindRepoRoot()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null && !File.Exists(Path.Combine(dir.FullName, ".env.example"))) dir = dir.Parent;
    return dir?.FullName ?? Directory.GetCurrentDirectory();
}
