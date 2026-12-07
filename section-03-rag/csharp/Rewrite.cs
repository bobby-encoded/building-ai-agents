
using System.Text.RegularExpressions;

namespace RagCitations;

public static partial class Rewrite
{
    public const int MaxRewrites = 3;

    public static readonly (string Phrase, string Replacement)[] Phrases =
    [
        ("a week", "7 days"),
        ("money back", "refund"),
        ("send it back", "return it"),
        ("send back", "return"),
        ("did not like", "change of mind"),
        ("changed my mind", "change of mind"),
        ("never showed up", "lost parcel"),
        ("never arrived", "lost parcel"),
        ("package", "parcel"),
        ("swap", "exchange"),
        ("chipped", "damaged"),
        ("close my account", "delete my account"),
        ("taxes", "import duties"),
        ("pay with", "payment methods"),
    ];

    public const string OfflineLabel = "offline stand-in: phrase table, not a real model";

    static Regex PhrasePattern(string phrase) => new(@"\b" + Regex.Escape(phrase) + @"\b", RegexOptions.IgnoreCase);

    static string SwapPhrase(string text, string phrase, string replacement) =>
        PhrasePattern(phrase).Replace(text, _ => replacement);

    public static string InShopWords(string question)
    {
        foreach (var (phrase, replacement) in Phrases) question = SwapPhrase(question, phrase, replacement);
        return question;
    }

    public static List<string> KeepOriginalFirst(string question, IEnumerable<string> rewrites)
    {
        var queries = new List<string> { question };
        foreach (var raw in rewrites)
        {
            var rewrite = raw.Trim();
            if (rewrite.Length > 0 && !queries.Any(q => q.Equals(rewrite, StringComparison.OrdinalIgnoreCase)))
                queries.Add(rewrite);
        }

        return queries.Take(1 + MaxRewrites).ToList();
    }


    public static List<string> OfflineRewrites(string question)
    {
        var matched = Phrases.Where(p => PhrasePattern(p.Phrase).IsMatch(question)).ToList();
        var rewrites = matched.Take(2).Select(p => SwapPhrase(question, p.Phrase, p.Replacement)).ToList();
        if (matched.Count > 1) rewrites.Add(InShopWords(question));
        return KeepOriginalFirst(question, rewrites);
    }

    static async Task<List<string>> LiveRewrites(string question)
    {
        var reply = await Answer.AskModel(Answer.FastModel,
            $"Rewrite the customer's question {MaxRewrites} different ways for searching an online "
            + "shop's help articles. Use the words a help article would use (refund, return, exchange, "
            + "parcel, delivery, payment). Reply with one rewrite per line and nothing else.",
            question);
        return KeepOriginalFirst(question, reply.Split('\n').Select(line => ListMarker().Replace(line, "")));
    }

    public static async Task<List<string>> Rewrites(string question, bool live) =>
        live ? await LiveRewrites(question) : OfflineRewrites(question);

    public static async Task<List<(int Doc, double Score)>> MultiQuerySearch(SearchIndex index, List<string> queries, int k)
    {
        var rankings = new List<List<(int Doc, double Score)>>();
        foreach (var query in queries)
        {
            rankings.Add(await index.VectorSearch(query, SearchIndex.Candidates));
            rankings.Add(await index.KeywordSearch(query, SearchIndex.Candidates));
        }

        return SearchIndex.ReciprocalRankFusion(rankings, k);
    }


    public static string OfflineHypothetical(string question) => InShopWords(question);

    static async Task<string> LiveHypothetical(string question) =>
        (await Answer.AskModel(Answer.FastModel,
            "Write a two-sentence answer to the customer's question as it might appear in an online "
            + "shop's help article. If you don't know the shop's policy, write a plausible one: the text "
            + "is only used for search, never shown to the customer.",
            question)).Trim();

    public static async Task<string> Hypothetical(string question, bool live) =>
        live ? await LiveHypothetical(question) : OfflineHypothetical(question);

    public static async Task<List<(int Doc, double Score)>> HydeSearch(SearchIndex index, string question, string answer, int k)
    {
        List<List<(int Doc, double Score)>> rankings =
        [
            await index.VectorSearch(question, SearchIndex.Candidates),
            await index.KeywordSearch(question, SearchIndex.Candidates),
        ];
        if (!answer.Trim().Equals(question.Trim(), StringComparison.OrdinalIgnoreCase))
            rankings.Add(await index.VectorSearch(answer, SearchIndex.Candidates));
        return SearchIndex.ReciprocalRankFusion(rankings, k);
    }


    public static async Task<(List<string> Queries, List<(int Doc, double Score)> Hits)> Search(
        SearchIndex index, string technique, string question, int k, bool live = false)
    {
        if (technique == "multi")
        {
            var queries = await Rewrites(question, live);
            return (queries, await MultiQuerySearch(index, queries, k));
        }

        var answer = await Hypothetical(question, live);
        return (KeepOriginalFirst(question, [answer]), await HydeSearch(index, question, answer, k));
    }

    [GeneratedRegex(@"^\s*(?:[-*]|\d+[.)])\s*")]
    private static partial Regex ListMarker();
}
