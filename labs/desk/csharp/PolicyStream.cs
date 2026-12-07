using RagCitations;
using System.Text.Json;

static class PolicyStream
{
    public static async Task Serve()
    {
        var cache = new Dictionary<(string, string, string, bool), List<string>>();
        while (Console.ReadLine() is { } line)
        {
            using var doc = JsonDocument.Parse(line);
            var request = doc.RootElement;
            string Get(string field) => request.GetProperty(field).GetString()!;
            var shop = Get("shop");
            var query = Get("query");
            bool fallback = request.GetProperty("delay").GetInt32() > request.GetProperty("budget").GetInt32();
            var key = (shop, Get("version"), query, fallback);
            bool cached = cache.TryGetValue(key, out var ids);
            if (!cached)
            {
                var chunks = new List<Chunk>();
                foreach (var row in request.GetProperty("rows").EnumerateArray())
                {
                    if (row.GetProperty("shop").GetString() != shop) continue;
                    var id = row.GetProperty("id").GetString()!;
                    chunks.Add(new Chunk(id, id, "Policy", row.GetProperty("text").GetString()!));
                }
                ids = [];
                if (chunks.Count > 0)
                {
                    var vectors = chunks.Select(c => Embeddings.Hashed(Ingest.TextForEmbedding(c))).ToList();
                    var index = new SearchIndex(chunks, vectors, Embeddings.EmbedderName(false, false));
                    var hits = await index.HybridSearch(query, 8);
                    if (!fallback) hits = index.RerankByKeyWords(query, hits);
                    ids = hits.Select(h => chunks[h.Doc].Id).ToList();
                }
                cache[key] = ids;
            }
            Console.WriteLine(JsonSerializer.Serialize(new { ids, cached, fallback }));
        }
    }
}
