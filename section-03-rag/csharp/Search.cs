
using System.Text.RegularExpressions;

namespace RagCitations;

public static partial class Keywords
{
    static readonly HashSet<string> Stopwords =
    [
        "a", "an", "and", "any", "are", "as", "at", "be", "been", "but", "by", "can", "could", "did", "do", "does",
        "for", "from", "get", "had", "has", "have", "how", "i", "if", "in", "into", "is", "it", "its", "just", "me",
        "my", "now", "of", "on", "one", "only", "or", "our", "out", "over", "should", "so", "than", "that", "the",
        "their", "them", "then", "there", "these", "they", "this", "to", "too", "until", "up", "us", "very", "was",
        "we", "were", "what", "when", "where", "which", "who", "why", "will", "with", "would", "you", "your",
    ];

    public static string Stem(string word)
    {
        if (word.Length > 5 && word.EndsWith("ies")) word = word[..^3] + "y";
        else if (word.Length > 5 && word.EndsWith("ing")) word = word[..^3];
        else if (word.Length > 4 && word.EndsWith("ed")) word = word[..^2];
        else if (word.Length > 3 && word.EndsWith('s') && !word.EndsWith("ss")) word = word[..^1];
        return word.Length > 4 && word.EndsWith('e') ? word[..^1] : word;
    }

    public static List<string> Terms(string text) =>
        Word().Matches(text.ToLowerInvariant()).Select(m => m.Value)
            .Where(t => t.Length > 1 && !Stopwords.Contains(t)).Select(Stem).ToList();

    [GeneratedRegex("[a-z0-9]+")]
    private static partial Regex Word();
}

public sealed class Bm25
{
    const double K1 = 1.5, B = 0.75;
    readonly List<Dictionary<string, int>> counts;
    readonly List<int> lengths;
    readonly double avgLength;
    readonly Dictionary<string, double> idf = [];

    public Bm25(List<List<string>> docs)
    {
        counts = docs.Select(d => d.GroupBy(t => t).ToDictionary(g => g.Key, g => g.Count())).ToList();
        lengths = docs.Select(d => d.Count).ToList();
        avgLength = docs.Count == 0 ? 0 : (double)lengths.Sum() / docs.Count;
        var docFreq = new Dictionary<string, int>();
        foreach (var terms in counts)
            foreach (var term in terms.Keys) docFreq[term] = docFreq.GetValueOrDefault(term) + 1;
        var n = docs.Count;
        foreach (var (term, df) in docFreq) idf[term] = Math.Log(1.0 + (n - df + 0.5) / (df + 0.5));
    }

    public double[] Scores(List<string> queryTerms)
    {
        var result = new double[counts.Count];
        for (var i = 0; i < counts.Count; i++)
        {
            var score = 0.0;
            foreach (var term in queryTerms)
            {
                var tf = counts[i].GetValueOrDefault(term);
                if (tf != 0)
                    score += idf[term] * tf * (K1 + 1) / (tf + K1 * (1 - B + B * lengths[i] / avgLength));
            }

            result[i] = score;
        }

        return result;
    }
}

public sealed class SearchIndex(List<Chunk> chunks, List<double[]> vectors, string embedder)
{
    public const int RrfK = 60;
    public const int Candidates = 20;
    public const double TitleBoost = 2.0;
    public const int RerankDepth = 8;

    public List<Chunk> Chunks { get; private set; } = chunks;
    public string Embedder { get; } = embedder;
    List<double[]> vectors = vectors;
    Bm25 bm25 = BodyField(chunks);
    Bm25 titles = TitleField(chunks);

    static Bm25 BodyField(List<Chunk> chunks) => new(chunks.Select(c => Keywords.Terms(Ingest.TextForEmbedding(c))).ToList());
    static Bm25 TitleField(List<Chunk> chunks) => new(chunks.Select(c => Keywords.Terms(c.Heading.Split(" > ")[^1])).ToList());

    public static async Task<SearchIndex> Build(string docsDir, bool live = false, bool local = false)
    {
        var chunks = Ingest.ChunkCorpus(docsDir);
        var embedder = Embeddings.EmbedderName(live, local);
        return new SearchIndex(chunks, await Embeddings.Embed(chunks.Select(Ingest.TextForEmbedding).ToList(), "document", embedder), embedder);
    }

    public async Task<(int Dropped, int Added)> UpdateFile(string path)
    {
        var name = Path.GetFileName(path);
        var kept = Chunks.Zip(vectors).Where(row => row.First.File != name).ToList();
        var dropped = Chunks.Count - kept.Count;
        var added = File.Exists(path) ? Ingest.ChunkFile(path) : [];
        var addedVectors = added.Count > 0
            ? await Embeddings.Embed(added.Select(Ingest.TextForEmbedding).ToList(), "document", Embedder) : [];
        var rows = kept.Concat(added.Zip(addedVectors))
            .OrderBy(row => row.First.File, StringComparer.Ordinal).ToList();
        Chunks = rows.Select(row => row.First).ToList();
        vectors = rows.Select(row => row.Second).ToList();
        bm25 = BodyField(Chunks);
        titles = TitleField(Chunks);
        return (dropped, added.Count);
    }

    public async Task<List<(int Doc, double Score)>> VectorSearch(string query, int k)
    {
        var q = (await Embeddings.Embed([query], "query", Embedder))[0];
        return Rank(vectors.Select(row => Dot(row, q)).ToArray(), k);
    }

    public Task<List<(int Doc, double Score)>> KeywordSearch(string query, int k)
    {
        var terms = Keywords.Terms(query);
        var body = bm25.Scores(terms);
        var title = titles.Scores(terms);
        return Task.FromResult(Rank(body.Select((score, i) => score + TitleBoost * title[i]).ToArray(), k));
    }

    public async Task<List<(int Doc, double Score)>> HybridSearch(string query, int k) =>
        ReciprocalRankFusion([await VectorSearch(query, Candidates), await KeywordSearch(query, Candidates)], k);

    public async Task<List<(int Doc, double Score)>> Search(string query, int k) =>
        RerankByKeyWords(query, await HybridSearch(query, RerankDepth)).Take(k).ToList();


    public static HashSet<string> KeyWords(string text) => Keywords.Terms(text).ToHashSet();

    public (HashSet<string> Wanted, HashSet<string> Found) KeyWordsFound(string query, int doc)
    {
        var wanted = KeyWords(query);
        var found = wanted.Intersect(KeyWords(Ingest.TextForEmbedding(Chunks[doc]))).ToHashSet();
        return (wanted, found);
    }

    public List<(int Doc, double Score)> RerankByKeyWords(string query, List<(int Doc, double Score)> hits) =>
        hits.OrderByDescending(h => KeyWordsFound(query, h.Doc).Found.Count).ToList();

    public (bool Good, string Why) Grade(string query, List<(int Doc, double Score)> hits)
    {
        var (wanted, found) = hits.Count > 0 ? KeyWordsFound(query, hits[0].Doc) : (KeyWords(query), []);
        return (wanted.Count > 0 && 2 * found.Count >= wanted.Count, $"{found.Count} of {wanted.Count} key words");
    }

    static double Dot(double[] a, double[] b)
    {
        var total = 0.0;
        for (var i = 0; i < Math.Min(a.Length, b.Length); i++) total += a[i] * b[i];
        return total;
    }

    public static List<(int Doc, double Score)> Rank(double[] scores, int k) =>
        Enumerable.Range(0, scores.Length).OrderByDescending(i => scores[i]).ThenBy(i => i)
            .Take(k).Where(i => scores[i] > 0).Select(i => (i, scores[i])).ToList();

    public static List<(int Doc, double Score)> ReciprocalRankFusion(List<List<(int Doc, double Score)>> rankings, int k)
    {
        var fused = new Dictionary<int, double>();
        foreach (var ranking in rankings)
            for (var position = 1; position <= ranking.Count; position++)
            {
                var doc = ranking[position - 1].Doc;
                fused[doc] = fused.GetValueOrDefault(doc) + 1.0 / (RrfK + position);
            }

        return fused.OrderByDescending(p => p.Value).ThenBy(p => p.Key).Take(k).Select(p => (p.Key, p.Value)).ToList();
    }
}
