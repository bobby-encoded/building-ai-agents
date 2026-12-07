using LadleLoom;
using RagCitations;
using System.Diagnostics;

if (args.Contains("--stream"))
{
    await PolicyStream.Serve();
    return;
}

var lab = Path.GetFullPath("..");
Environment.SetEnvironmentVariable("DESK_DATA", Path.GetFullPath(Path.Combine(lab, "../../section-16-capstone/data")));
var desk = new Library();
var sections = desk.Sections;
var chunks = sections.Select(s => new Chunk(s.Key, s.Key.Split('#')[0], s.Heading, s.Text)).ToList();
var vectors = chunks.Select(c => Embeddings.Hashed(Ingest.TextForEmbedding(c))).ToList();
var index = new SearchIndex(chunks, vectors, Embeddings.EmbedderName(false, false));
var cases = File.ReadLines(Path.Combine(lab, args.Contains("--reserve") ? "reserve.tsv" : "cases.tsv")).Skip(1).Select(l => l.Split('\t')).ToList();
foreach (var row in cases)
    if (row[2] != "-" && !HasFacts(desk.Article(row[2]), row[3])) throw new InvalidDataException(row[0]);

async Task<Section?> Retrieve(string mode, string q)
{
    if (mode == "desk") return desk.Search(q, 1).Hits.FirstOrDefault()?.Section;
    var ranked = await index.HybridSearch(q, 8);
    if (mode == "rerank") ranked = index.RerankByKeyWords(q, ranked);
    return ranked.Count > 0 ? sections[ranked[0].Doc] : null;
}

foreach (string mode in new[] { "desk", "hybrid", "rerank" })
{
    var totals = new[] { "pass", "miss", "escalate", "decline" }.ToDictionary(k => k, k => 0);
    var times = new List<double>();
    for (int i = 0; i < (args.Contains("--time") ? 30 : 1); i++)
    {
        foreach (var row in cases)
        {
            var start = Stopwatch.GetTimestamp();
            var q = row[1];
            var section = await Retrieve(mode, q);
            var wanted = Library.KeyWords(q);
            bool good = section != null && wanted.Count > 0 && 2 * wanted.Count(section.Terms.Contains) >= wanted.Count;
            var sentence = good ? Library.AnswerSentence(q, section!.Text) : "";
            times.Add(Stopwatch.GetElapsedTime(start).TotalMicroseconds);
            if (i > 0) continue;
            var source = section?.Key ?? "-";
            var result = sentence.Length == 0 ? (row[2] == "-" ? "decline" : "escalate")
                : source == row[2] && HasFacts(sentence, row[3]) ? "pass" : "miss";
            totals[result]++;
            Console.WriteLine($"{mode} {row[0]} {result} | {source} | {(sentence.Length > 0 ? sentence : "-")}");
        }
    }
    Console.WriteLine(mode + " " + string.Join(" ", totals.Select(t => $"{t.Key}={t.Value}")));
    if (args.Contains("--time"))
        Console.WriteLine($"{mode} p95={times.Order().ElementAt((int)Math.Ceiling(.95 * times.Count) - 1):F0} us, model calls=0");
}

static bool HasFacts(string text, string facts) => facts.Split("; ").All(text.Contains);
