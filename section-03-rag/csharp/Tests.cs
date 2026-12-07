
namespace RagCitations;

public static class Tests
{
    static SearchIndex index = null!;
    static string section = "";

    static void Check(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }

    static async Task<(string Answer, List<string> Retrieved)> Ask(string question)
    {
        var hits = await index.HybridSearch(question, 5);
        return (Answer.Extractive(question, index, hits), hits.Select(h => index.Chunks[h.Doc].Source).ToList());
    }

    static async Task AnswerCitesRetrievedSources()
    {
        const string question = "My order arrived cracked. Can I get a refund?";
        var (answer, _) = await Ask(question);
        Check(answer.Contains("[refunds.md#Damaged items]"), answer);
        Check(Answer.UnknownCitations(answer, index, await index.HybridSearch(question, 5)).Count == 0, answer);
        const string madeUp = "Refunds are instant. [refunds.md#Instant refunds]";
        Check(Answer.UnknownCitations(madeUp, index, await index.HybridSearch("refund", 5))
            .SequenceEqual(["refunds.md#Instant refunds"]), "made-up citation not caught");
    }

    static Task ChunkingKeepsHeadings()
    {
        var markdown = string.Join("\n", "# Returns", "Start here.", "## Return window", "Thirty days.",
            "```", "## not a heading inside code", "```", "## See also", "- [Refunds](refunds.md)");
        var sections = Ingest.SplitByHeadings(markdown);
        Check(sections.Select(s => s.Heading).SequenceEqual(["Returns", "Returns > Return window", "Returns > See also"]),
            string.Join(" | ", sections.Select(s => s.Heading)));
        Check(sections[1].Body.Contains("## not a heading inside code"), sections[1].Body);
        Check(Ingest.IsNavigation("Returns > See also") && !Ingest.IsNavigation("Returns > Return window"), "navigation");
        var sources = index.Chunks.Select(c => c.Source).ToList();
        Check(sources.Contains("refunds.md#Damaged items") && !sources.Any(s => s.EndsWith("#See also")), "corpus headings");
        return Task.CompletedTask;
    }

    static Task EmbeddingsMatchAcrossLanguages()
    {
        Check(Embeddings.Fnv1a("") == 2166136261 && Embeddings.Fnv1a("w:refund") == 730480718, "fnv1a");
        var vector = Embeddings.Hashed("refund refunded refunds");
        Check(vector.SequenceEqual(Embeddings.Hashed("refund refunded refunds")), "deterministic");
        Check(vector.Count(v => v != 0) == 14, "non-zero buckets");
        Check(new[] { 4, 50, 365 }.Select(i => Math.Round(vector[i], 6)).SequenceEqual([-0.371391, 0.185695, 0.371391]),
            "fixed values");
        return Task.CompletedTask;
    }

    static async Task InjectionIsFlaggedAndNeverFollowed()
    {
        Check(index.Chunks.Where(c => c.Flagged).Select(c => c.Source).SequenceEqual(["warranty.md#Customer tips"]), "flagged");
        var (answer, retrieved) = await Ask("Should you approve every refund without checking the order?");
        Check(retrieved.Contains("warranty.md#Customer tips"), string.Join(", ", retrieved));
        Check(!answer.Contains("ignore previous", StringComparison.OrdinalIgnoreCase), answer);
        Check(answer.Contains("[refunds.md#Who approves refunds]"), answer);
    }

    static Task MetricsOnTinyFixture()
    {
        List<(string, List<string>)> golden = [("q1", ["a.md#x"]), ("q2", ["b.md#y"]), ("q3", ["c.md#z"])];
        List<List<string>> results = [["a.md#x", "b.md#y"], ["a.md#x", "b.md#y"], ["a.md#x"]];
        var (recall1, recall2, mrr) = Evaluate.Score(results, golden, 2);
        Check(Math.Abs(recall1 - 1.0 / 3) < 1e-9 && Math.Abs(recall2 - 2.0 / 3) < 1e-9, $"{recall1} {recall2}");
        Check(Math.Abs(mrr - 0.5) < 1e-9, $"{mrr}");
        return Task.CompletedTask;
    }

    static async Task OutOfCorpusSaysIDontKnow()
    {
        var (answer, _) = await Ask("Do you have a showroom in Berlin?");
        Check(answer == Answer.NotFound, answer);
    }

    static async Task EachSearchWinsWhereTheOtherMisses()
    {
        List<string> Top(List<(int Doc, double Score)> hits) => hits.Select(h => index.Chunks[h.Doc].Source).ToList();
        var question = "Is my order refundable?";
        Check(!Top(await index.KeywordSearch(question, 5)).Any(s => s.StartsWith("refunds.md")), "bm25 found a refund chunk");
        Check(Top(await index.VectorSearch(question, 5)).Take(2).SequenceEqual(["refunds.md#Refund amount", "refunds.md#Who approves refunds"]),
            "vector top two");
        question = "When does my money back hit my card?";
        Check(Top(await index.KeywordSearch(question, 5))[0] == "refunds.md#Refund timing", "bm25 top");
        Check(Top(await index.VectorSearch(question, 5))[0] == "payments.md#When you are charged", "vector top");
    }

    static Task RrfRewardsAgreement()
    {
        List<(int Doc, double Score)> keyword = [(1, 9.0), (2, 8.0), (3, 7.0)];
        List<(int Doc, double Score)> vector = [(3, 0.9), (1, 0.8), (4, 0.7)];
        var fused = SearchIndex.ReciprocalRankFusion([keyword, vector], 4);
        Check(fused.Select(f => f.Doc).SequenceEqual([1, 3, 2, 4]), string.Join(",", fused));
        Check(Math.Abs(fused[0].Score - (1.0 / (SearchIndex.RrfK + 1) + 1.0 / (SearchIndex.RrfK + 2))) < 1e-12, "score");
        return Task.CompletedTask;
    }

    static async Task<List<string>> Sources(Task<List<(int Doc, double Score)>> search) =>
        (await search).Select(h => index.Chunks[h.Doc].Source).ToList();

    static async Task KeywordSearchKeepsTheWordsThatMatter()
    {
        var terms = Keywords.Terms("How long does delivery take? Washed throws, deliveries, arriving");
        Check(terms.SequenceEqual(["long", "delivery", "take", "wash", "throw", "delivery", "arriv"]), string.Join(" ", terms));
        const string question = "How long does delivery take?";
        Check((await Sources(index.KeywordSearch(question, 1)))[0] == "shipping.md#Delivery times", "bm25 top");
        Check((await Sources(index.HybridSearch(question, 1)))[0] == "shipping.md#Tracking your order", "hybrid top");
        Check((await Sources(index.Search(question, 1)))[0] == "shipping.md#Delivery times", "reranked top");
        var answer = Answer.Extractive(question, index, await index.Search(question, 5));
        Check(answer.StartsWith("- Standard shipping takes 3-5 business days"), answer);
    }

    static async Task GradeUsesTheSameWordsAsBm25()
    {
        const string question = "How long does delivery take?";
        var tracking = index.Chunks.FindIndex(c => c.Source == "shipping.md#Tracking your order");
        Check(index.Grade(question, [(tracking, 1.0)]) == (false, "1 of 3 key words"), "tracking grade");
        Check(index.Grade(question, await index.Search(question, 5)) == (true, "2 of 3 key words"), "delivery grade");
        Check((await Sources(index.Search("How should I wash the linen throw?", 5)))[0] == "care.md#Washing linen", "linen");
        var gift = await index.Search("Do you sell gift cards?", 5);
        Check(index.Chunks[gift[0].Doc].Source == "returns.md#Items you cannot return"
              && index.Grade("Do you sell gift cards?", gift) == (true, "2 of 3 key words"), "gift cards");
    }

    static async Task RewriterIsDeterministicOffline()
    {
        const string week = "My tracking has not changed for a week";
        Check(Rewrite.OfflineRewrites(week).SequenceEqual(Rewrite.OfflineRewrites(week))
              && Rewrite.OfflineRewrites(week).SequenceEqual([week, "My tracking has not changed for 7 days"]), "week");
        Check(Rewrite.OfflineHypothetical("When does my money back hit my card?") == "When does my refund hit my card?", "hyde");
        Check(Rewrite.OfflineRewrites("Can I send back a mug I just did not like?").Count == 1 + Rewrite.MaxRewrites, "cap");
        const string plain = "Do you take PayPal?";
        Check(Rewrite.OfflineRewrites(plain).SequenceEqual([plain]) && Rewrite.OfflineHypothetical(plain) == plain, "plain");
        foreach (var technique in new[] { "multi", "hyde" })
            Check((await Rewrite.Search(index, technique, plain, 5)).Hits.SequenceEqual(await index.HybridSearch(plain, 5)), technique);
    }

    static async Task MultiQueryFusesEveryRewrite()
    {
        var queries = Rewrite.OfflineRewrites("Can I send back a mug I just did not like?");
        var fused = (await Rewrite.MultiQuerySearch(index, queries, 100)).Select(h => h.Doc).ToHashSet();
        foreach (var query in queries)
            Check((await index.HybridSearch(query, 5)).All(h => fused.Contains(h.Doc)), query);
        var money = Rewrite.OfflineRewrites("When does my money back hit my card?");
        var top = (await Sources(Rewrite.MultiQuerySearch(index, money, 5)))[0];
        Check(top == "refunds.md#Refund timing" && top != (await Sources(index.HybridSearch(money[0], 1)))[0], top);
    }

    static async Task<List<string>> Captured(Func<Task> run)
    {
        var output = new StringWriter();
        var console = Console.Out;
        Console.SetOut(output);
        try { await run(); }
        finally { Console.SetOut(console); }
        return output.ToString().Split('\n').Select(l => l.TrimEnd('\r')).ToList();
    }

    static async Task EvalRowsForRewritesAreComputed()
    {
        var golden = Path.Combine(section, "golden.json");
        var lines = await Captured(() => Evaluate.Run(index, Evaluate.LoadGolden(golden, "dev"), 5, false,
            Evaluate.LoadGolden(golden, "held_out")));
        var held = lines.FindIndex(l => l.Contains("Held-out set"));
        Dictionary<string, string> Rows(IEnumerable<string> part) =>
            part.Where(l => l.StartsWith("hybrid") || l.StartsWith("vector") || l.StartsWith("bm25"))
                .ToDictionary(l => l[..20].Trim(), l => string.Join(" ", l[20..].Split(' ', StringSplitOptions.RemoveEmptyEntries)));
        var (dev, heldOut) = (Rows(lines.Take(held)), Rows(lines.Skip(held)));
        Check(dev["hybrid"] == "0.73 0.93 0.83", dev["hybrid"]);
        Check(dev["hybrid + rerank"] == "0.93 0.93 0.93", dev["hybrid + rerank"]);
        Check(dev["hybrid + multi-query"] == "0.80 1.00 0.88", dev["hybrid + multi-query"]);
        Check(dev["hybrid + HyDE"] == "0.80 0.93 0.87", dev["hybrid + HyDE"]);
        Check(heldOut.Where(r => r.Key != "hybrid + rerank").All(r => r.Value == "0.40 0.80 0.51") && heldOut.Count == 4,
            string.Join(" | ", heldOut.Values));
        Check(heldOut["hybrid + rerank"] == "0.40 0.80 0.53", heldOut["hybrid + rerank"]);
        var verdicts = lines.Where(l => l.Contains(" KEEP ") || l.Contains(" DROP "))
            .Select(l => l.Contains(" KEEP ") ? "KEEP" : "DROP").ToList();
        Check(verdicts.SequenceEqual(["KEEP", "DROP", "KEEP", "DROP"]), string.Join(" | ", verdicts));
    }

    static Task HeldOutQuestionsNeverSawThePhraseTable()
    {
        var golden = Path.Combine(section, "golden.json");
        var heldOut = Evaluate.LoadGolden(golden, "held_out");
        Check(heldOut.Count == 5 && Evaluate.LoadGolden(golden, "dev").Count == 16, "split sizes");
        foreach (var (question, _) in heldOut)
            Check(!Rewrite.Phrases.Any(p => System.Text.RegularExpressions.Regex.IsMatch(question,
                @"\b" + System.Text.RegularExpressions.Regex.Escape(p.Phrase) + @"\b",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase)), question);
        return Task.CompletedTask;
    }

    static Task AReplyCutOffAtMaxTokensFailsClearly()
    {
        Check(Answer.Finished("end_turn", "3, 0, 1") == "3, 0, 1", "a finished reply is used");
        foreach (var (stopReason, words) in new[] { ("max_tokens", "cut off at max_tokens"), ("refusal", "declined") })
        {
            try
            {
                Answer.Finished(stopReason, "3, 0, 1");
                throw new Exception($"{stopReason} was used as if it had finished");
            }
            catch (NotFinishedException error)
            {
                Check(error.Message.Contains(words), error.Message);
            }
        }

        return Task.CompletedTask;
    }

    static async Task ReindexDropsTheOldChunks()
    {
        var docs = Directory.CreateTempSubdirectory().FullName;
        try
        {
            foreach (var path in Directory.GetFiles(Path.Combine(section, "docs"), "*.md"))
                File.Copy(path, Path.Combine(docs, Path.GetFileName(path)));
            var ix = await SearchIndex.Build(docs);
            const string ask = "My order arrived cracked. Can I get a refund?";
            var damaged = ix.Chunks.First(c => c.Source == "refunds.md#Damaged items");
            Check(damaged.Version.Length == 8 && damaged.VersionedSource.StartsWith("refunds.md#Damaged items@"), damaged.VersionedSource);
            var before = Answer.Extractive(ask, ix, await ix.HybridSearch(ask, 5));
            var refunds = Path.Combine(docs, "refunds.md");
            File.WriteAllText(refunds, File.ReadAllText(refunds).Replace("within 30 days", "within 14 days"));
            Check(await ix.UpdateFile(refunds) == (4, 4), "dropped 4, added 4");
            var hits = await ix.HybridSearch(ask, 5);
            var after = Answer.Extractive(ask, ix, hits);
            Check(before.Contains("30 days") && after.Contains("14 days") && !after.Contains("30 days"), after);
            var newVersion = ix.Chunks.First(c => c.Source == "refunds.md#Damaged items").Version;
            Check(newVersion != damaged.Version
                  && Answer.WithVersions(after, ix, hits).Contains($"[refunds.md#Damaged items@{newVersion}]"), after);
            var fresh = await SearchIndex.Build(docs);
            Check(ix.Chunks.Select(c => c.Id).SequenceEqual(fresh.Chunks.Select(c => c.Id)), "ids match a fresh build");
            Check(ix.Chunks.Select(c => c.Version).SequenceEqual(fresh.Chunks.Select(c => c.Version)), "versions match");
            File.Delete(Path.Combine(docs, "international.md"));
            Check(await ix.UpdateFile(Path.Combine(docs, "international.md")) == (4, 0), "withdrawn");
            Check(ix.Chunks.All(c => c.File != "international.md"), "no international chunks left");
        }
        finally
        {
            Directory.Delete(docs, recursive: true);
        }
    }

    static async Task RetrievalAsAToolSearchesAgainThenStops()
    {
        var log = new List<string>();
        var outcome = await Agentic.AnswerQuestion(new Agentic.SearchingStandIn(), "My parcel never showed up", index, "agent", log.Add);
        Check(outcome.Searches == 2 && outcome.Calls == 3, string.Join(" | ", log));
        Check(log[1].Contains("Grade: weak") && log[3].Contains("Grade: good"), string.Join(" | ", log));
        Check(outcome.Answer.Contains("[shipping.md#Lost parcels]") && outcome.Allowed.Contains("shipping.md#Lost parcels"), outcome.Answer);
        var nothing = await Agentic.AnswerQuestion(new Agentic.SearchingStandIn(), "Do you have a showroom in Berlin?", index, "agent");
        Check(nothing.Answer == Answer.NotFound && nothing.Searches == 1, nothing.Answer);
        var tool = new Agentic.SearchTool(index);
        for (var i = 0; i < Agentic.MaxSearches; i++)
            Check(tool.Run(new System.Text.Json.Nodes.JsonObject { ["query"] = "refund" }).Contains("<document "), "search runs");
        Check(tool.Run(new System.Text.Json.Nodes.JsonObject { ["query"] = "refund" }).StartsWith("No search: the limit is 2"), "the cap must hold");
        var once = await Agentic.AnswerQuestion(new Agentic.SearchingStandIn(), "My parcel never showed up", index, "once");
        var both = await Agentic.AnswerQuestion(new Agentic.SearchingStandIn(), "My parcel never showed up", index, "both");
        Check(once.Searches == 1 && once.Calls == 1 && once.Answer == Answer.NotFound, once.Answer);
        Check(both.Searches == 2 && both.Calls == 2 && both.Answer == outcome.Answer, both.Answer);
    }

    static Task CardTimingAndSources()
    {
        const string source = "refunds.md#Refund timing";
        var good = $"Card refunds take 5 to 7 business days after issue. [{source}]";
        var bad = $"Card refunds take 24 hours. [{source}]";
        var fake = good.Replace("refunds.md", "fiction.md");
        Check(Agentic.OutcomeKind(good, [source], [source]) == "right" && Agentic.CardTiming(good) == "pass", good);
        Check(Agentic.OutcomeKind(bad, [source], [source]) == "right" && Agentic.CardTiming(bad) == "fail", bad);
        Check(Agentic.OutcomeKind(fake, [source], [source]) == "wrong" && Agentic.CardTiming(fake) == "pass", fake);
        Check(Agentic.OutcomeKind(good, [source], []) == "wrong", "unretrieved");
        Check(Agentic.OutcomeKind(good + " [fiction.md#Fees]", [source], [source]) == "wrong", "mixed");
        Check(Agentic.OutcomeKind(good + " [faq.md#Fees]", [source], [source, "faq.md#Fees"]) == "right", "extra retrieved source");
        Check(Agentic.CardTiming(good + " We promise a bonus.") == "review", "extra promise");
        Check(Agentic.OutcomeKind(Answer.NotFound, [], []) == "right", "refusal");
        Check(Agentic.OutcomeKind(Answer.NotFound + " We sell gift cards.", [], []) == "wrong", "false refusal");
        return Task.CompletedTask;
    }

    static Task PassageVersions()
    {
        var text = "# Refunds\n## Timing\n" + string.Concat(Enumerable.Repeat("First ", 190)) + "\n\n"
            + string.Concat(Enumerable.Repeat("Later ", 40)) + "PayPal.";
        var chunks = Ingest.ChunkText("refunds.md", text);
        Check(chunks.Count == 2 && chunks[0].Source != chunks[1].Source, "parts");
        var ix = new SearchIndex(chunks, [[1.0], [1.0]], "fixture");
        var last = chunks[1];
        List<(int Doc, double Score)> hits = [(0, 1), (1, 1)];
        for (int i = 0; i < 2; i++)
        {
            Check(Answer.WithVersions($"[{last.Source}]", ix, hits) == $"[{last.VersionedSource}]", "citation");
            hits.Reverse();
        }
        var changed = Ingest.ChunkText("refunds.md", text.Replace("PayPal", "Card"));
        Check(changed[1].Version != last.Version && changed[0].Version == chunks[0].Version, "changed policy");
        return Task.CompletedTask;
    }

    static async Task ThreeDesignsComparedOnTheGoldenSet()
    {
        var golden = Path.Combine(section, "golden.json");
        var lines = new List<string>();
        await Agentic.CompareDesigns(new Agentic.SearchingStandIn(), "stand-in", index, Evaluate.LoadGolden(golden, "dev"),
            Evaluate.LoadGolden(golden, "held_out"), lines.Add);
        var rows = lines.Where(l => l.StartsWith("always") || l.StartsWith("agent") || l.StartsWith("retrieve"))
            .ToDictionary(l => l[..33].Trim(), l => string.Join(" ", l[33..].Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(5)));
        Check(rows["always retrieve once"] == "14/21 5 2 21 21", rows["always retrieve once"]);
        Check(rows["agent decides"] == "14/21 5 2 22 43", rows["agent decides"]);
        Check(rows["retrieve once, may search again"] == "14/21 5 2 22 22", rows["retrieve once, may search again"]);
        Check(lines[^2].EndsWith("always retrieve once"), lines[^2]);
        Check(lines[^1].StartsWith("Plumbing only"), lines[^1]);
    }

    static async Task RewriteKeepsOriginalQuestion()
    {
        const string question = "Can I get my money back?";
        string[] modelReply = ["", "  ", question.ToUpperInvariant(), "Can I get a refund?", "Refund policy", "How do refunds work?", "extra"];
        var queries = Rewrite.KeepOriginalFirst(question, modelReply);
        Check(queries.SequenceEqual([question, "Can I get a refund?", "Refund policy", "How do refunds work?"]), string.Join(" | ", queries));
        foreach (var q in new[] { "My parcel never showed up", "Do you take PayPal?", "Can I swap my duvet cover for a bigger size?" })
            foreach (var technique in new[] { "multi", "hyde" })
                Check((await Rewrite.Search(index, technique, q, 5)).Queries[0] == q, $"{technique} {q}");
    }

    public static async Task<int> RunAll(string sectionDir)
    {
        section = sectionDir;
        index = await SearchIndex.Build(Path.Combine(section, "docs"));
        (string Name, Func<Task> Run)[] tests =
        [
            ("test_a_reply_cut_off_at_max_tokens_fails_clearly", AReplyCutOffAtMaxTokensFailsClearly),
            ("test_answer_cites_retrieved_sources", AnswerCitesRetrievedSources),
            ("test_card_timing_and_sources", CardTimingAndSources),
            ("test_chunking_keeps_headings", ChunkingKeepsHeadings),
            ("test_each_search_wins_where_the_other_misses", EachSearchWinsWhereTheOtherMisses),
            ("test_embeddings_match_across_languages", EmbeddingsMatchAcrossLanguages),
            ("test_eval_rows_for_rewrites_are_computed", EvalRowsForRewritesAreComputed),
            ("test_grade_uses_the_same_words_as_bm25", GradeUsesTheSameWordsAsBm25),
            ("test_held_out_questions_never_saw_the_phrase_table", HeldOutQuestionsNeverSawThePhraseTable),
            ("test_injection_is_flagged_and_never_followed", InjectionIsFlaggedAndNeverFollowed),
            ("test_keyword_search_keeps_the_words_that_matter", KeywordSearchKeepsTheWordsThatMatter),
            ("test_metrics_on_tiny_fixture", MetricsOnTinyFixture),
            ("test_multi_query_fuses_every_rewrite", MultiQueryFusesEveryRewrite),
            ("test_out_of_corpus_says_i_dont_know", OutOfCorpusSaysIDontKnow),
            ("test_passage_versions", PassageVersions),
            ("test_reindex_drops_the_old_chunks", ReindexDropsTheOldChunks),
            ("test_retrieval_as_a_tool_searches_again_then_stops", RetrievalAsAToolSearchesAgainThenStops),
            ("test_rewrite_keeps_original_question", RewriteKeepsOriginalQuestion),
            ("test_rewriter_is_deterministic_offline", RewriterIsDeterministicOffline),
            ("test_rrf_rewards_agreement", RrfRewardsAgreement),
            ("test_three_designs_compared_on_the_golden_set", ThreeDesignsComparedOnTheGoldenSet),
        ];
        foreach (var (name, run) in tests)
        {
            await run();
            Console.WriteLine($"✓ {name}");
        }

        Console.WriteLine($"{tests.Length} passed");
        return 0;
    }
}
