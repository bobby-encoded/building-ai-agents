
using System.Text.Json;

namespace RagCitations;

public static class Evaluate
{
    public static List<(string Question, List<string> Expected)> LoadGolden(string path, string? split = null)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.EnumerateArray()
            .Where(row => split is null
                          || (row.TryGetProperty("split", out var s) ? s.GetString() : "dev") == split)
            .Select(row => (row.GetProperty("question").GetString()!,
                            row.GetProperty("expected").EnumerateArray().Select(e => e.GetString()!).ToList()))
            .ToList();
    }

    public static List<(string Question, List<string> Expected)> Answerable(List<(string Question, List<string> Expected)> golden) =>
        golden.Where(g => g.Expected.Count > 0).ToList();

    public static double RecallAtK(List<string> ranked, List<string> expected, int k)
    {
        var top = ranked.Take(k).ToList();
        var found = expected.Count(top.Contains);
        return (double)found / expected.Count;
    }

    public static double ReciprocalRank(List<string> ranked, List<string> expected, int k)
    {
        var top = ranked.Take(k).ToList();
        for (var position = 1; position <= top.Count; position++)
            if (expected.Contains(top[position - 1])) return 1.0 / position;
        return 0.0;
    }

    public static (double Recall1, double RecallK, double Mrr) Score(
        List<List<string>> results, List<(string Question, List<string> Expected)> golden, int k)
    {
        double r1 = 0, rk = 0, mrr = 0;
        for (var i = 0; i < Math.Min(results.Count, golden.Count); i++)
        {
            r1 += RecallAtK(results[i], golden[i].Expected, 1);
            rk += RecallAtK(results[i], golden[i].Expected, k);
            mrr += ReciprocalRank(results[i], golden[i].Expected, k);
        }

        double n = golden.Count;
        return (r1 / n, rk / n, mrr / n);
    }

    static List<bool> TopHitRight(List<List<string>> results, List<(string Question, List<string> Expected)> golden) =>
        results.Zip(golden).Select(x => x.First.Count > 0 && x.Second.Expected.Contains(x.First[0])).ToList();

    public static string Verdict(string name, (double Recall1, double RecallK, double Mrr) baseline,
        (double Recall1, double RecallK, double Mrr) result, int k, int fixedCount, int brokenCount)
    {
        var better = result.RecallK > baseline.RecallK + 1e-9 || result.Mrr > baseline.Mrr + 1e-9;
        var worse = result.RecallK < baseline.RecallK - 1e-9 || result.Mrr < baseline.Mrr - 1e-9;
        var change = $"recall@{k} {baseline.RecallK:F2} → {result.RecallK:F2}, MRR {baseline.Mrr:F2} → {result.Mrr:F2}";
        var call = better && !worse ? $"KEEP  {change} (rank 1: fixes {fixedCount}, breaks {brokenCount})"
            : worse ? $"DROP  {change}: worse than plain hybrid on at least one metric"
            : "DROP  no change on recall@k or MRR: an extra model call for nothing";
        return $"  {name,-21} {call}";
    }

    public static async Task Run(SearchIndex index, List<(string Question, List<string> Expected)> golden, int k = 5,
        bool live = false, List<(string Question, List<string> Expected)>? heldOut = null)
    {
        var noAnswer = golden.Count - Answerable(golden).Count + (heldOut?.Count ?? 0) - Answerable(heldOut ?? []).Count;
        golden = Answerable(golden);
        heldOut = heldOut is null ? null : Answerable(heldOut);
        Func<string, int, Task<List<(int Doc, double Score)>>> reranked = live
            ? async (q, n) => await Answer.Rerank(q, index, await index.HybridSearch(q, SearchIndex.RerankDepth), n)
            : index.Search;
        var methods = new (string Name, Func<string, int, Task<List<(int Doc, double Score)>>> Search)[]
        {
            ("vector", index.VectorSearch), ("bm25", index.KeywordSearch), ("hybrid", index.HybridSearch),
            ("hybrid + rerank", reranked),
            ("hybrid + multi-query", async (q, n) => (await Rewrite.Search(index, "multi", q, n, live)).Hits),
            ("hybrid + HyDE", async (q, n) => (await Rewrite.Search(index, "hyde", q, n, live)).Hits),
        };
        var rewriter = live ? $"{Answer.ModelLabel}: {Answer.FastModel}" : Rewrite.OfflineLabel;
        var held = heldOut is { Count: > 0 } ? $" + {heldOut.Count} held out" : "";
        Console.WriteLine($"Golden set: {golden.Count} dev questions{held}   embedder: {index.Embedder}   k={k}");
        if (noAnswer > 0)
            Console.WriteLine($"            (and {noAnswer} with no answer in the articles: no right chunk to rank, so retrieval as a tool scores it)");
        Console.WriteLine($"Reranker:   {(live ? $"{Answer.ModelLabel}: {Answer.FastModel}" : "key words (offline stand-in, not a model)")}");
        Console.WriteLine($"Rewriter:   {rewriter}\n");
        if (held.Length > 0)
            Console.WriteLine("Dev set: the questions you look at and tune on (the phrase table was written from these)");
        var (scores, right, results) = await RunMethods(index, methods, golden, k);
        var misses = results["hybrid"].Zip(golden)
            .Where(x => x.First.Count == 0 || !x.Second.Expected.Contains(x.First[0]))
            .Select(x => $"  \"{x.Second.Question}\"  wanted {x.Second.Expected[0]}, got "
                         + (x.First.Count > 0 ? x.First[0] : "nothing"))
            .ToList();
        Console.WriteLine($"\nHybrid misses at rank 1: {misses.Count}");
        foreach (var line in misses) Console.WriteLine(line);

        var heldScores = new Dictionary<string, (double Recall1, double RecallK, double Mrr)>();
        var heldRight = new Dictionary<string, List<bool>>();
        if (held.Length > 0)
        {
            Console.WriteLine($"\nHeld-out set: {heldOut!.Count} questions nobody tuned on (one question moves recall by {1.0 / heldOut.Count:F2})");
            (heldScores, heldRight, _) = await RunMethods(index, methods[2..], heldOut, k);
        }

        Console.WriteLine("\nRewrites: keep one only if it beats plain hybrid"
                          + (held.Length > 0 ? " on the held-out set" : "") + ". Each costs a model call per question.");
        foreach (var (label, name) in new[] { ("multi-query", "hybrid + multi-query"), ("HyDE", "hybrid + HyDE") })
            foreach (var (where, sc, rt) in new[] { ("dev", scores, right), ("held out", heldScores, heldRight) })
            {
                if (sc.Count == 0) continue;
                var pairs = rt["hybrid"].Zip(rt[name]).ToList();
                var fixedCount = pairs.Count(p => p.Second && !p.First);
                var brokenCount = pairs.Count(p => p.First && !p.Second);
                var title = held.Length > 0 ? $"{(where == "dev" ? label : ""),-12} {where}" : label;
                Console.WriteLine(Verdict(title, sc["hybrid"], sc[name], k, fixedCount, brokenCount));
            }
    }

    static async Task<(Dictionary<string, (double Recall1, double RecallK, double Mrr)> Scores,
        Dictionary<string, List<bool>> Right, Dictionary<string, List<List<string>>> Results)> RunMethods(
        SearchIndex index, (string Name, Func<string, int, Task<List<(int Doc, double Score)>>> Search)[] methods,
        List<(string Question, List<string> Expected)> golden, int k)
    {
        Console.WriteLine($"{"method",-20} {"recall@1",9} {$"recall@{k}",9} {"MRR",6}");
        var scores = new Dictionary<string, (double Recall1, double RecallK, double Mrr)>();
        var right = new Dictionary<string, List<bool>>();
        var results = new Dictionary<string, List<List<string>>>();
        foreach (var (name, search) in methods)
        {
            var ranked = new List<List<string>>();
            foreach (var (question, _) in golden)
                ranked.Add((await search(question, k)).Select(h => index.Chunks[h.Doc].Source).ToList());
            results[name] = ranked;
            scores[name] = Score(ranked, golden, k);
            right[name] = TopHitRight(ranked, golden);
            var (r1, rk, mrr) = scores[name];
            Console.WriteLine($"{name,-20} {r1,9:F2} {rk,9:F2} {mrr,6:F2}");
        }

        return (scores, right, results);
    }
}
