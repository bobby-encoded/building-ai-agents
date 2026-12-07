
using RagCitations;

Console.OutputEncoding = System.Text.Encoding.UTF8;

const string DefaultAsk = "My order arrived cracked. Can I get a refund?";
const int TopK = 5;
var rewriteNames = new Dictionary<string, string> { ["multi"] = "multi-query", ["hyde"] = "HyDE" };

var section = FindSectionDir();
LoadDotEnv(Path.Combine(Path.GetDirectoryName(section)!, ".env"));

if (args.Contains("--test")) return await Tests.RunAll(section);

try
{
    var rest = args.ToList();
    var live = rest.Contains("--live");
    if (live && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY")))
    {
        Console.WriteLine("✗ --live needs ANTHROPIC_API_KEY (put it in .env at the repo root)");
        return 1;
    }
    var technique = "";
    if (rest.IndexOf("--rewrite") is var at and >= 0)
    {
        technique = at + 1 < rest.Count ? rest[at + 1] : "";
        if (!rewriteNames.ContainsKey(technique))
        {
            Console.WriteLine("--rewrite takes multi or hyde");
            return 2;
        }

        rest.RemoveRange(at, 2);
    }

    var local = rest.Contains("--local") && !live;
    Answer.UseLocalModel = local;
    var real = live || local;
    var words = rest.Where(a => a is not ("--live" or "--local" or "--eval" or "--compare" or "--reindex" or "--agent")).ToArray();
    if (rest.Contains("--reindex"))
    {
        await Reindex(section, words.Length > 0 ? string.Join(" ", words) : DefaultAsk);
        return 0;
    }

    var index = await SearchIndex.Build(Path.Combine(section, "docs"), live, local);

    if (rest.Contains("--agent"))
    {
        await Agentic.Run(index, words.Length > 0 ? string.Join(" ", words) : "My parcel never showed up", live, local,
            rest.Contains("--eval"), section);
        return 0;
    }

    if (rest.Contains("--eval"))
    {
        var golden = Path.Combine(section, "golden.json");
        await Evaluate.Run(index, Evaluate.LoadGolden(golden, "dev"), TopK, real, Evaluate.LoadGolden(golden, "held_out"));
        return 0;
    }

    var ask = words.Length > 0 ? string.Join(" ", words) : DefaultAsk;
    if (rest.Contains("--compare"))
    {
        await Compare(index, ask);
        return 0;
    }

    Console.WriteLine($"Question: {ask}");
    var mode = live ? $"live: {Answer.SmartModel} answers, {Answer.FastModel} reranks"
        : local ? $"local: {Answer.LocalModel} reranks and answers (Ollama, on this machine)"
        : "offline: extractive stand-in, not a real model";
    Console.WriteLine($"Mode:     {mode}");
    Console.WriteLine($"Index:    {index.Chunks.Count} chunks from {index.Chunks.Select(c => c.File).Distinct().Count()} articles, "
                      + $"embedder {index.Embedder}");
    foreach (var chunk in index.Chunks.Where(c => c.Flagged))
        Console.WriteLine($"Flagged:  {chunk.Source} looks like a prompt injection. It stays data, never instructions.");

    var depth = SearchIndex.RerankDepth;
    List<(int Doc, double Score)> hits;
    var queryCount = 1;
    if (technique.Length > 0)
    {
        (var queries, hits) = await Rewrite.Search(index, technique, ask, depth, real);
        queryCount = queries.Count;
        Console.WriteLine($"\nRewrite:  {rewriteNames[technique]} ({(real ? $"{Answer.ModelLabel}: {Answer.FastModel}" : Rewrite.OfflineLabel)})");
        for (var n = 0; n < queries.Count; n++)
        {
            var label = n == 0 ? "original" : technique == "hyde" ? "answer" : $"rewrite {n}";
            Console.WriteLine($"  {label,-9} {queries[n]}");
        }
    }
    else
    {
        hits = await index.HybridSearch(ask, depth);
    }

    var across = technique.Length > 0 ? $" across {queryCount} queries" : "";
    Console.WriteLine($"\nRetrieved (hybrid BM25 + vector, fused with RRF{across}):");
    for (var n = 0; n < hits.Count; n++)
        Console.WriteLine($"  {n + 1}  {hits[n].Score:F4}  {index.Chunks[hits[n].Doc].Source}");
    var before = hits.Select(h => h.Doc).ToList();
    hits = real ? await Answer.Rerank(ask, index, hits, TopK) : index.RerankByKeyWords(ask, hits).Take(TopK).ToList();
    var by = real ? Answer.FastModel : "key words (offline stand-in, not a model)";
    Console.WriteLine($"\nReranked by {by}, top {TopK} of {before.Count}:");
    for (var n = 0; n < hits.Count; n++)
        Console.WriteLine($"  {n + 1}  was {before.IndexOf(hits[n].Doc) + 1}  {index.Chunks[hits[n].Doc].Source}");

    var answer = real ? await Answer.Generate(ask, index, hits) : Answer.Extractive(ask, index, hits);
    Console.WriteLine($"\nAnswer{(real ? "" : " (offline stand-in: retrieved sentences, quoted as-is)")}:\n{answer}");
    var (cited, bad) = (Answer.CitationsIn(answer), Answer.UnknownCitations(answer, index, hits));
    Console.WriteLine(bad.Count > 0 ? $"\nCitations: {bad.Count} NOT in the retrieved set: {string.Join(", ", bad)}"
        : cited.Count == 0 && answer.Trim() != Answer.NotFound ? "\nCitations: none, but the answer isn't \"I don't know\": treat it as uncited"
        : $"\nCitations: {(cited.Count > 0 ? $"{cited.Count} checked, all point at retrieved chunks" : "none")}");
    return 0;
}
catch (NotFinishedException error)
{
    Console.WriteLine($"✗ {error.Message}");
    return 1;
}

static async Task Reindex(string section, string ask)
{
    var docs = Directory.CreateTempSubdirectory().FullName;
    try
    {
        foreach (var path in Directory.GetFiles(Path.Combine(section, "docs"), "*.md"))
            File.Copy(path, Path.Combine(docs, Path.GetFileName(path)));
        var index = await SearchIndex.Build(docs);
        Console.WriteLine($"Question: {ask}");
        Console.WriteLine($"Index:    {index.Chunks.Count} chunks from {index.Chunks.Select(c => c.File).Distinct().Count()} articles "
                          + "(a copy of docs/ in a temp folder)");

        async Task<string> FirstLine()
        {
            var hits = await index.Search(ask, TopK);
            return Answer.WithVersions(Answer.Extractive(ask, index, hits), index, hits).Split('\n')[0];
        }

        Console.WriteLine($"\nBefore:   {await FirstLine()}");
        var refunds = Path.Combine(docs, "refunds.md");
        File.WriteAllText(refunds, File.ReadAllText(refunds).Replace("within 30 days", "within 14 days"));
        Console.WriteLine("Edit:     refunds.md, \"within 30 days\" → \"within 14 days\"");
        var (dropped, added) = await index.UpdateFile(refunds);
        Console.WriteLine($"Re-index: refunds.md only: dropped {dropped} chunks, added {added}");
        Console.WriteLine($"After:    {await FirstLine()}");
        File.Delete(Path.Combine(docs, "international.md"));
        (dropped, added) = await index.UpdateFile(Path.Combine(docs, "international.md"));
        Console.WriteLine($"\nWithdraw: international.md deleted: dropped {dropped} chunks, added {added}; "
                          + $"now {index.Chunks.Count} chunks from {index.Chunks.Select(c => c.File).Distinct().Count()} articles");
    }
    finally
    {
        Directory.Delete(docs, recursive: true);
    }
}

static async Task Compare(SearchIndex index, string ask)
{
    Console.WriteLine($"Question: {ask}");
    Console.WriteLine($"Index:    {index.Chunks.Count} chunks from {index.Chunks.Select(c => c.File).Distinct().Count()} articles, "
                      + $"embedder {index.Embedder}");
    (string Title, List<(int Doc, double Score)> Hits)[] searches =
    [
        ("BM25 (exact words)", await index.KeywordSearch(ask, TopK)),
        ($"Vector ({index.Embedder})", await index.VectorSearch(ask, TopK)),
        ("Hybrid (both, fused with RRF)", await index.HybridSearch(ask, TopK)),
    ];
    foreach (var (title, hits) in searches)
    {
        Console.WriteLine($"\n{title}:");
        for (var n = 0; n < hits.Count; n++)
            Console.WriteLine($"  {n + 1}  {hits[n].Score:F4}  {index.Chunks[hits[n].Doc].Source}");
        if (hits.Count == 0) Console.WriteLine("  (nothing: no chunk shares a word with the question)");
    }
}

static void LoadDotEnv(string path)
{
    if (!File.Exists(path)) return;
    foreach (var raw in File.ReadAllLines(path))
    {
        var line = raw.Trim();
        var eq = line.IndexOf('=');
        if (eq <= 0 || line.StartsWith('#')) continue;
        var (key, value) = (line[..eq], line[(eq + 1)..]);
        if (value.Length > 0 && Environment.GetEnvironmentVariable(key) is null)
            Environment.SetEnvironmentVariable(key, value);
    }
}

static string FindSectionDir()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "golden.json"))) dir = dir.Parent;
    return dir?.FullName ?? throw new DirectoryNotFoundException("Can't find golden.json above the build folder.");
}
