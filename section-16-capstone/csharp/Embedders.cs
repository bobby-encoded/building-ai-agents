using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using OnTopicCheck;

namespace LadleLoom;

public sealed class ApiEmbedder : IOnTopicEmbedder
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(300) };
    const int Attempts = 5;
    public string Name { get; }
    readonly string model, url, key;

    static string Env(string name, string fallback) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : fallback;

    public ApiEmbedder(string provider)
    {
        var voyage = provider == "voyage";
        model = voyage ? Env("VOYAGE_MODEL", "voyage-4") : Env("OPENAI_EMBED_MODEL", "text-embedding-3-small");
        url = (voyage ? Env("VOYAGE_BASE_URL", "https://ai.mongodb.com/v1") : Env("OPENAI_BASE_URL", "https://api.openai.com/v1")) + "/embeddings";
        key = Env(voyage ? "VOYAGE_API_KEY" : "OPENAI_API_KEY", "");
        if (key.Length == 0)
            throw new DeskExit($"DESK_EMBED={provider} needs {(voyage ? "VOYAGE" : "OPENAI")}_API_KEY in section-16-capstone/.env");
        Name = $"{provider}:{model}";
    }

    public List<double[]> Embed(IReadOnlyList<string> texts) => Post(texts, "document");

    public List<double[]> EmbedQuery(IReadOnlyList<string> texts) => Post(texts, "query");

    List<double[]> Post(IReadOnlyList<string> texts, string kind)
    {
        var body = new JsonObject { ["model"] = model, ["input"] = new JsonArray(texts.Select(t => (JsonNode?)JsonValue.Create(t)).ToArray()) };
        if (Name.StartsWith("voyage:", StringComparison.Ordinal)) body["input_type"] = kind;
        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var response = Http.Send(request);
            var code = (int)response.StatusCode;
            if (attempt < Attempts && (code == 429 || code >= 500))
            {
                var wait = WaitSeconds(response.Headers.RetryAfter?.Delta?.TotalSeconds, attempt);
                Console.Error.WriteLine($"{Name}: HTTP {code}, waiting {wait:F0} s (try {attempt} of {Attempts})");
                Thread.Sleep(TimeSpan.FromSeconds(wait));
                continue;
            }
            response.EnsureSuccessStatusCode();
            return Vectors(response);
        }
    }

    public static double WaitSeconds(double? retryAfter, int attempt) =>
        Math.Min(retryAfter ?? 5.0 * Math.Pow(2, attempt - 1), 60.0);

    static List<double[]> Vectors(HttpResponseMessage response)
    {
        var data = JsonNode.Parse(response.Content.ReadAsStringAsync().GetAwaiter().GetResult())!["data"]!.AsArray();
        return data.OrderBy(d => d!["index"]!.GetValue<int>())
            .Select(d => HashedEmbedder.Normalize(d!["embedding"]!.AsArray().Select(x => x!.GetValue<double>()).ToArray())).ToList();
    }
}

public static class Embedders
{
    public static readonly string[] Kinds = ["hashed", "local", "voyage", "openai"];

    public static IOnTopicEmbedder Make(string? kind = null)
    {
        kind = string.IsNullOrEmpty(kind) ? Environment.GetEnvironmentVariable("DESK_EMBED") : kind;
        kind = string.IsNullOrEmpty(kind) ? "hashed" : kind;
        if (!Kinds.Contains(kind)) throw new DeskExit($"DESK_EMBED must be one of {string.Join(", ", Kinds)}, not '{kind}'");
        return kind switch
        {
            "local" => new OllamaEmbedder(),
            "voyage" or "openai" => new ApiEmbedder(kind),
            _ => new HashedEmbedder(),
        };
    }
}
