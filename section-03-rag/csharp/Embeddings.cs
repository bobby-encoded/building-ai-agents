
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RagCitations;

public static partial class Embeddings
{
    public const int HashDim = 512;

    static readonly HashSet<string> Stopwords =
    [
        "a", "an", "and", "any", "are", "as", "at", "be", "by", "can", "do", "does", "for", "from", "get", "has",
        "have", "how", "i", "if", "in", "is", "it", "its", "long", "many", "me", "much", "my", "of", "on", "or",
        "our", "so", "take", "that", "the", "there", "this", "to", "we", "what", "when", "where", "which", "who",
        "why", "will", "with", "you", "your",
    ];

    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(300) };

    public static List<string> Tokenize(string text) =>
        Word().Matches(text.ToLowerInvariant()).Select(m => m.Value)
            .Where(t => t.Length > 1 && !Stopwords.Contains(t)).ToList();

    public static uint Fnv1a(string text)
    {
        uint h = 0x811C9DC5;
        foreach (var b in Encoding.UTF8.GetBytes(text))
        {
            h ^= b;
            h *= 0x01000193;
        }

        return h;
    }

    public static double[] Hashed(string text)
    {
        var vector = new double[HashDim];
        foreach (var word in Tokenize(text))
        {
            var padded = $"#{word}#";
            var features = new List<string> { $"w:{word}" };
            for (var i = 0; i < padded.Length - 2; i++) features.Add($"c:{padded.Substring(i, 3)}");
            foreach (var feature in features)
            {
                var h = Fnv1a(feature);
                vector[h % HashDim] += ((h >> 31) & 1) == 0 ? 1.0 : -1.0;
            }
        }

        for (var i = 0; i < HashDim; i++) vector[i] = Math.CopySign(Math.Log(1.0 + Math.Abs(vector[i])), vector[i]);
        return Normalize(vector);
    }

    public static double[] Normalize(double[] vector)
    {
        var total = 0.0;
        foreach (var v in vector) total += v * v;
        var norm = Math.Sqrt(total);
        if (norm == 0) norm = 1.0;
        return vector.Select(v => v / norm).ToArray();
    }

    public static string EmbedderName(bool live, bool local = false)
    {
        if (local && Env("LOCAL_EMBED_MODEL") is { } localModel) return "ollama:" + localModel;
        if (live && Env("VOYAGE_API_KEY") is not null) return "voyage:" + (Env("VOYAGE_MODEL") ?? "voyage-4");
        if (live && Env("OPENAI_API_KEY") is not null) return "openai:" + (Env("OPENAI_EMBED_MODEL") ?? "text-embedding-3-small");
        return $"hashed-trigram-{HashDim}";
    }

    public static async Task<List<double[]>> Embed(IReadOnlyList<string> texts, string kind, string embedder)
    {
        if (embedder.StartsWith("hashed")) return texts.Select(Hashed).ToList();
        var (provider, model) = (embedder.Split(':', 2)[0], embedder.Split(':', 2)[1]);
        var vectors = new List<double[]>();
        for (var start = 0; start < texts.Count; start += 64)
        {
            var batch = texts.Skip(start).Take(64).ToList();
            vectors.AddRange(provider == "ollama"
                ? await PostEmbeddings((Env("LOCAL_BASE_URL") ?? "http://127.0.0.1:11434/v1") + "/embeddings",
                    "ollama", new { input = batch, model })
                : provider == "voyage"
                ? await PostEmbeddings((Env("VOYAGE_BASE_URL") ?? "https://ai.mongodb.com/v1") + "/embeddings",
                    Env("VOYAGE_API_KEY")!, new { input = batch, model, input_type = kind })
                : await PostEmbeddings((Env("OPENAI_BASE_URL") ?? "https://api.openai.com/v1") + "/embeddings",
                    Env("OPENAI_API_KEY")!, new { input = batch, model }));
        }

        return vectors;
    }

    static async Task<List<double[]>> PostEmbeddings(string url, string key, object payload)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var response = await Http.SendAsync(request);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("data").EnumerateArray()
            .OrderBy(d => d.GetProperty("index").GetInt32())
            .Select(d => Normalize(d.GetProperty("embedding").EnumerateArray().Select(x => x.GetDouble()).ToArray()))
            .ToList();
    }

    static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;

    [GeneratedRegex("[a-z0-9]+")]
    private static partial Regex Word();
}
