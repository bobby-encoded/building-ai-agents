using OnTopicCheck;

using System.Text;
using System.Text.RegularExpressions;

namespace LadleLoom;

public sealed record Section(string Key, string Heading, string Text, List<string> Removed, List<string> Terms);

public sealed record Hit(Section Section, double Score);

public sealed record Found(List<Hit> Hits, bool Good, string Why);

public sealed record Skill(string Name, string Description, string Body);

public sealed class Library
{
    static readonly HashSet<string> Stopwords = [.. """
        a an and are as at be but by can do does did for from get got has have how i if in into is it its
        me my of on or our please so than that the their them then there these they this to us was we what when where which
        who why will with would you your yours still after before about any anything just also need want like should could
        """.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)];
    const double K1 = 1.2, B = 0.75;
    static readonly Regex Word = new("[a-z0-9]+", RegexOptions.CultureInvariant);
    static readonly Regex LongWord = new("[a-z]{4,}", RegexOptions.CultureInvariant);
    static readonly Regex SentenceEnd = new(@"(?<=[.!?])\s+", RegexOptions.CultureInvariant);

    public static readonly string[] Searches = ["bm25", "vector", "hybrid", "rerank"];
    const int RerankDepth = 5;

    public List<Section> Sections { get; }
    public List<Skill> Skills { get; }
    public string Mode { get; }
    public IModel? Model { get; set; }
    public List<Step> Reranks { get; } = [];
    IOnTopicEmbedder? embedder;
    List<double[]>? vectors;
    readonly double average;
    readonly Dictionary<string, double> idf = [];

    public static string SearchMode(string? mode = null)
    {
        mode = string.IsNullOrEmpty(mode) ? Environment.GetEnvironmentVariable("DESK_SEARCH") : mode;
        mode = string.IsNullOrEmpty(mode) ? "bm25" : mode;
        if (!Searches.Contains(mode))
            throw new DeskExit($"DESK_SEARCH must be one of {string.Join(", ", Searches)}, not '{mode}'");
        return mode;
    }

    public Library(string? mode = null, IOnTopicEmbedder? embedder = null)
    {
        Mode = SearchMode(mode);
        this.embedder = embedder;
        Sections = LoadSections(Path.Combine(Config.Data, "articles"));
        average = (double)Sections.Sum(s => s.Terms.Count) / Sections.Count;
        var n = Sections.Count;
        var frequency = new Dictionary<string, int>();
        foreach (var s in Sections)
            foreach (var t in s.Terms.Distinct())
                frequency[t] = frequency.GetValueOrDefault(t) + 1;
        foreach (var (t, df) in frequency) idf[t] = Math.Log(1 + (n - df + 0.5) / (df + 0.5));
        Skills = LoadSkills(Path.Combine(Config.Data, "skills"));
    }

    public static string Stem(string word)
    {
        if (word.Length > 4 && word.EndsWith("ies", StringComparison.Ordinal)) return word[..^3] + "y";
        if (word.Length > 4 && new[] { "ches", "shes", "sses", "xes" }.Any(e => word.EndsWith(e, StringComparison.Ordinal))) return word[..^2];
        if (word.Length > 3 && word.EndsWith('s') && !word.EndsWith("ss", StringComparison.Ordinal) && !word.EndsWith("us", StringComparison.Ordinal)) return word[..^1];
        if (word.Length > 5 && word.EndsWith("ing", StringComparison.Ordinal)) return word[..^3];
        return word;
    }

    public static List<string> Tokens(string text) => [.. Word.Matches(text.ToLowerInvariant()).Select(m => Stem(m.Value))];

    public static List<string> KeyWords(string text)
    {
        var seen = new List<string>();
        foreach (var w in Word.Matches(text.ToLowerInvariant()).Select(m => m.Value))
            if (!Stopwords.Contains(w) && !seen.Contains(Stem(w))) seen.Add(Stem(w));
        return seen;
    }

    public static HashSet<string> LongWords(string text) =>
        [.. LongWord.Matches(text.ToLowerInvariant()).Select(m => m.Value).Where(w => !Stopwords.Contains(w)).Select(Stem)];

    public static string[] Lines(string text)
    {
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        return text.EndsWith('\n') || text.EndsWith('\r') ? lines[..^1] : lines;
    }

    public static List<string> Sentences(string text) =>
        [.. SentenceEnd.Split(text.Replace("\n", " ")).Where(x => x.Length > 0)];

    static List<Section> LoadSections(string folder)
    {
        var sections = new List<Section>();
        foreach (var path in Directory.GetFiles(folder, "*.md").OrderBy(p => p, StringComparer.Ordinal))
        {
            var name = Path.GetFileName(path);
            foreach (var block in Regex.Split(File.ReadAllText(path, Encoding.UTF8), "^## ", RegexOptions.Multiline).Skip(1))
            {
                var at = block.IndexOf('\n');
                var heading = (at < 0 ? block : block[..at]).Trim();
                var body = at < 0 ? "" : block[(at + 1)..];
                var (kept, removed) = (new List<string>(), new List<string>());
                foreach (var line in Lines(body.Trim()))
                    (Guardrails.InjectionHits(line).Count > 0 ? removed : kept).Add(line);
                var text = string.Join("\n", kept).Trim();
                if (heading == "See also") continue;
                sections.Add(new Section($"{name}#{heading}", heading, text, removed, [.. Tokens(heading), .. Tokens(heading), .. Tokens(text)]));
            }
        }
        return sections;
    }

    static List<Skill> LoadSkills(string folder)
    {
        var skills = new List<Skill>();
        foreach (var dir in Directory.GetDirectories(folder).OrderBy(p => p, StringComparer.Ordinal))
        {
            var path = Path.Combine(dir, "SKILL.md");
            if (!File.Exists(path)) continue;
            var parts = File.ReadAllText(path, Encoding.UTF8).Split("---\n", 3);
            var fields = parts[1].Trim().Split('\n').Select(line => line.Split(": ", 2)).ToDictionary(p => p[0], p => p[1]);
            skills.Add(new Skill(fields["name"], fields["description"], parts[2].Trim()));
        }
        return skills;
    }

    public string Article(string key) => Sections.FirstOrDefault(s => s.Key == key)?.Text ?? "";

    public string Label()
    {
        if (Mode == "bm25") return "bm25";
        var kind = Environment.GetEnvironmentVariable("DESK_EMBED") is { Length: > 0 } k ? k : "hashed";
        var embeddings = kind == "hashed" ? "hashed vectors, not a real model"
            : kind == "local" ? (Environment.GetEnvironmentVariable("LOCAL_EMBED_MODEL") is { Length: > 0 } m ? m : "embeddinggemma") : kind;
        if (Mode != "rerank") return $"{Mode} ({embeddings})";
        var reranker = Model is { Real: true } ? Model.Name : "key words";
        return $"rerank ({embeddings}; reranked by {reranker})";
    }

    public List<int> Bm25Ranking(string question)
    {
        var wanted = KeyWords(question);
        var scores = new List<double>();
        foreach (var s in Sections)
        {
            var score = 0.0;
            foreach (var t in wanted)
            {
                var tf = s.Terms.Count(x => x == t);
                if (tf > 0) score += idf[t] * tf * (K1 + 1) / (tf + K1 * (1 - B + B * s.Terms.Count / average));
            }
            scores.Add(score);
        }
        return [.. Enumerable.Range(0, scores.Count).OrderBy(i => -scores[i]).ThenBy(i => i).Where(i => scores[i] > 0)];
    }

    readonly Dictionary<string, double[]> queryVectors = [];

    public void EmbedQueries(IEnumerable<string> questions)
    {
        embedder ??= Embedders.Make();
        vectors ??= embedder.Embed([.. Sections.Select(s => $"{s.Heading}\n{s.Text}")]);
        var missing = questions.Distinct().Where(q => !queryVectors.ContainsKey(q)).ToList();
        if (missing.Count == 0) return;
        var found = embedder is ApiEmbedder api ? api.EmbedQuery(missing) : embedder.Embed(missing);
        for (var i = 0; i < missing.Count; i++) queryVectors[missing[i]] = found[i];
    }

    public List<int> VectorRanking(string question)
    {
        EmbedQueries([question]);
        return Builds.Search().VectorRanking(queryVectors[question], vectors!);
    }

    public List<int> Ranking(string question)
    {
        if (Mode == "bm25") return Bm25Ranking(question);
        if (Mode == "vector") return VectorRanking(question);
        var fused = Builds.Search().Fuse([Bm25Ranking(question), VectorRanking(question)]);
        if (Mode == "hybrid") return fused;
        return [.. Rerank(question, fused.Take(RerankDepth).ToList()), .. fused.Skip(RerankDepth)];
    }

    List<int> Rerank(string question, List<int> shortlist)
    {
        var search = Builds.Search();
        if (Model is not { Real: true })
            return search.RerankByKeyWords([.. KeyWords(question)], [.. shortlist.Select(i => (i, Sections[i].Terms.ToHashSet()))]);
        var prompt = search.RerankPrompt(question, [.. shortlist.Select(i => (Sections[i].Heading, Sections[i].Text))]);
        var step = Model.Next("You rank help articles for a shop's support desk.", [new Msg { Role = "user", Text = prompt }], []).GetAwaiter().GetResult();
        Reranks.Add(step);
        var reply = step.Text ?? "";
        var best = shortlist[search.Pick(reply, shortlist.Count)];
        return [best, .. shortlist.Where(i => i != best)];
    }

    public Found Search(string question, int k = 3)
    {
        var wanted = KeyWords(question);
        var order = Ranking(question).Take(k).ToList();
        var hits = order.Select((i, rank) => new Hit(Sections[i], 1.0 / (rank + 1))).ToList();
        if (hits.Count == 0) return new Found([], false, $"0 of {wanted.Count} key words");
        var found = wanted.Where(w => hits[0].Section.Terms.Contains(w)).ToList();
        var good = wanted.Count > 0 && 2 * found.Count >= wanted.Count;
        return new Found(hits, good, $"{found.Count} of {wanted.Count} key words");
    }

    public (string Answer, string Key) Answer(string question)
    {
        var found = Search(question);
        if (!found.Good) return ("", "");
        var section = found.Hits[0].Section;
        var sentence = AnswerSentence(question, section.Text);
        return sentence.Length > 0 ? ($"{sentence} [{section.Key}]", section.Key) : ("", "");
    }

    public static string AnswerSentence(string question, string text)
    {
        var wanted = KeyWords(question).ToHashSet();
        var sentences = Sentences(text);
        var scores = sentences.Select(x => Tokens(x).ToHashSet().Count(wanted.Contains)).ToList();
        if (scores.Count == 0 || scores.Max() == 0) return "";
        return sentences[scores.IndexOf(scores.Max())];
    }


    public static Skill? PickSkill(string question, List<Skill> skills)
    {
        var asked = LongWords(question);
        var scores = skills.Select(s => LongWords(s.Description).Count(asked.Contains)).ToList();
        return scores.Count > 0 && scores.Max() > 0 ? skills[scores.IndexOf(scores.Max())] : null;
    }

    public static string SkillAnswer(string question, Skill skill)
    {
        var rules = Lines(skill.Body).Where(line => line.StartsWith("- ", StringComparison.Ordinal)).Select(line => line[2..]).ToList();
        var asked = LongWords(question);
        var scores = rules.Select(r => LongWords(r).Count(asked.Contains)).ToList();
        return $"{rules[scores.IndexOf(scores.Max())]} [{skill.Name}]";
    }
}
