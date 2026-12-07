
using System.Text;
using System.Text.Json.Nodes;

namespace MemorySection;

public static class LocalModel
{
    public static readonly string Model = Environment.GetEnvironmentVariable("LOCAL_MODEL") is { Length: > 0 } m ? m : "gemma4:e4b-it-q4_K_M";
    public static readonly string BaseUrl = Environment.GetEnvironmentVariable("LOCAL_BASE_URL") is { Length: > 0 } u ? u : "http://127.0.0.1:11434/v1";
    const string Prompt = "Summarise these earlier turns of a support chat in one short sentence, for the agent to read before " +
                          "its next reply. Reply with the sentence only.";
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };

    public static string Summarise(List<Turn> older)
    {
        var chat = string.Join("\n", older.Select(t => $"{t.Role}: {t.Text}"));
        var body = new JsonObject
        {
            ["model"] = Model, ["temperature"] = 0, ["max_tokens"] = 2000,
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "system", ["content"] = Prompt },
                                         new JsonObject { ["role"] = "user", ["content"] = chat }),
        };
        using var response = Http.PostAsync($"{BaseUrl}/chat/completions", new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"))
                                 .GetAwaiter().GetResult();
        response.EnsureSuccessStatusCode();
        var text = JsonNode.Parse(response.Content.ReadAsStringAsync().GetAwaiter().GetResult())!["choices"]![0]!["message"]!["content"]?.GetValue<string>() ?? "";
        return string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    public static string Available()
    {
        try
        {
            using var quick = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            var models = JsonNode.Parse(quick.GetStringAsync($"{BaseUrl}/models").GetAwaiter().GetResult())!["data"]!.AsArray();
            return models.Any(x => x!["id"]!.GetValue<string>() == Model) ? "" : $"{Model} isn't pulled yet. Run: ollama pull {Model}";
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            return $"No model server at {BaseUrl}. Start Ollama (open the app, or run: ollama serve).";
        }
    }
}
