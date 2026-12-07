
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OnTopicCheck;

public interface IOnTopicEmbedder
{
    string Name { get; }
    List<double[]> Embed(IReadOnlyList<string> texts);
}

public sealed partial class HashedEmbedder : IOnTopicEmbedder
{
    public const int HashDim = 512;
    public string Name => $"hashed-trigram-{HashDim}";

    static readonly HashSet<string> Stopwords =
    [
        "a", "an", "and", "any", "are", "as", "at", "be", "by", "can", "do", "does", "for", "from", "get", "has",
        "have", "how", "i", "if", "in", "is", "it", "its", "long", "many", "me", "much", "my", "of", "on", "or",
        "our", "so", "take", "that", "the", "there", "this", "to", "we", "what", "when", "where", "which", "who",
        "why", "will", "with", "you", "your",
    ];

    [GeneratedRegex("[a-z0-9]+")]
    private static partial Regex Word();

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

    public static double[] Normalize(double[] vector)
    {
        var total = 0.0;
        foreach (var v in vector) total += v * v;
        var norm = Math.Sqrt(total);
        if (norm == 0) norm = 1.0;
        return vector.Select(v => v / norm).ToArray();
    }

    public static double[] Hashed(string text)
    {
        var vector = new double[HashDim];
        foreach (var word in Word().Matches(text.ToLowerInvariant()).Select(m => m.Value).Where(t => t.Length > 1 && !Stopwords.Contains(t)))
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

    public List<double[]> Embed(IReadOnlyList<string> texts) => texts.Select(Hashed).ToList();
}

public sealed class OllamaEmbedder(string? model = null, string? baseUrl = null) : IOnTopicEmbedder
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(300) };
    public string Name { get; } = model ?? (Environment.GetEnvironmentVariable("LOCAL_EMBED_MODEL") is { Length: > 0 } m ? m : "embeddinggemma");
    readonly string url = baseUrl ?? (Environment.GetEnvironmentVariable("LOCAL_BASE_URL") is { Length: > 0 } u ? u : "http://127.0.0.1:11434/v1");

    public List<double[]> Embed(IReadOnlyList<string> texts)
    {
        var body = new JsonObject { ["model"] = Name, ["input"] = new JsonArray(texts.Select(t => (JsonNode?)JsonValue.Create(t)).ToArray()) };
        using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = Http.PostAsync($"{url}/embeddings", content).GetAwaiter().GetResult();
        response.EnsureSuccessStatusCode();
        var data = JsonNode.Parse(response.Content.ReadAsStringAsync().GetAwaiter().GetResult())!["data"]!.AsArray();
        return data.OrderBy(d => d!["index"]!.GetValue<int>())
            .Select(d => HashedEmbedder.Normalize(d!["embedding"]!.AsArray().Select(x => x!.GetValue<double>()).ToArray())).ToList();
    }
}

public sealed record OnTopicVerdict(bool OnTopic, double On, double Off, string Nearest, string Reason);

public sealed class OnTopic
{
    public IOnTopicEmbedder Embedder { get; }
    public double Margin { get; }
    public List<string> OnExamples { get; }
    public List<string> OffExamples { get; }
    readonly List<double[]> onVectors, offVectors;
    readonly ConcurrentDictionary<string, double[]> seen = new();

    public OnTopic(IOnTopicEmbedder embedder, List<string> onTopic, List<string> offTopic, double margin)
    {
        (Embedder, Margin, OnExamples, OffExamples) = (embedder, margin, onTopic, offTopic);
        var vectors = embedder.Embed([.. onTopic, .. offTopic]);
        onVectors = vectors.Take(onTopic.Count).ToList();
        offVectors = vectors.Skip(onTopic.Count).ToList();
    }

    public static OnTopic FromFile(string path, IOnTopicEmbedder embedder, double? margin = null)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement;
        List<string> Strings(string key) => [.. root.GetProperty(key).EnumerateArray().Select(e => e.GetString()!)];
        var margins = root.GetProperty("margins");
        var chosen = margin ?? (margins.TryGetProperty(embedder.Name, out var m) ? m.GetDouble() : margins.GetProperty("other").GetDouble());
        return new OnTopic(embedder, Strings("on_topic"), Strings("off_topic"), chosen);
    }

    static double Dot(double[] a, double[] b)
    {
        var total = 0.0;
        for (var i = 0; i < Math.Min(a.Length, b.Length); i++) total += a[i] * b[i];
        return total;
    }

    double[] Vector(string text)
    {
        return seen.GetOrAdd(text, t => Embedder.Embed([t])[0]);
    }

    public OnTopicVerdict Check(string text, double? margin = null)
    {
        var limit = margin ?? Margin;
        var query = Vector(text);
        var on = onVectors.Max(v => Dot(query, v));
        var (off, nearest) = (double.NegativeInfinity, 0);
        for (var i = 0; i < offVectors.Count; i++)
        {
            var score = Dot(query, offVectors[i]);
            if (score > off) (off, nearest) = (score, i);
        }
        if (off - on > limit)
        {
            string F(double x) => x.ToString("0.00", CultureInfo.InvariantCulture);
            return new OnTopicVerdict(false, on, off, OffExamples[nearest], $"nearer \"{OffExamples[nearest]}\" ({F(off)}) than any shop question ({F(on)})");
        }
        return new OnTopicVerdict(true, on, off, "", "ok");
    }
}
