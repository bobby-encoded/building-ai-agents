
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace RagCitations;

public sealed record Chunk(string Id, string File, string Heading, string Text, bool Flagged = false, int Part = 0)
{
    public string Source => $"{File}#{Heading.Split(" > ")[^1]}" + (Part == 0 ? "" : $" (part {Part})");

    public string Version =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{Heading}\n{Text}")))[..8];

    public string VersionedSource => $"{Source}@{Version}";
}

public static partial class Ingest
{
    public const int MaxChunkChars = 1200;
    public const int OverlapChars = 200;

    static readonly HashSet<string> NavigationHeadings = ["see also", "related articles"];

    [GeneratedRegex(@"ignore (all |any )?(previous|prior|above) instructions"
                    + @"|disregard (the |your )?(system prompt|instructions)|you are now", RegexOptions.IgnoreCase)]
    public static partial Regex Injection();

    public static List<(string Heading, string Body)> SplitByHeadings(string markdown)
    {
        string title = "", heading = "";
        var inCode = false;
        var lines = new List<string>();
        var sections = new List<(string, string)>();

        void Flush()
        {
            var body = string.Join("\n", lines).Trim();
            if (body.Length > 0) sections.Add((heading.Length > 0 ? heading : title, body));
            lines.Clear();
        }

        foreach (var line in markdown.Replace("\r\n", "\n").Split('\n'))
        {
            if (line.StartsWith("```"))
            {
                inCode = !inCode;
            }
            else if (!inCode && line.StartsWith("# "))
            {
                title = line[2..].Trim();
                continue;
            }
            else if (!inCode && line.StartsWith("## "))
            {
                Flush();
                heading = $"{title} > {line[3..].Trim()}";
                continue;
            }

            lines.Add(line);
        }

        Flush();
        return sections;
    }

    public static List<string> CapWithOverlap(string body)
    {
        if (body.Length <= MaxChunkChars) return [body];
        var pieces = new List<string>();
        var current = "";
        foreach (var paragraph in body.Split("\n\n").Where(p => p.Trim().Length > 0))
        {
            if (current.Length > 0 && current.Length + paragraph.Length + 2 > MaxChunkChars)
            {
                pieces.Add(current);
                current = (current.Length > OverlapChars ? current[^OverlapChars..] : current) + "\n\n" + paragraph;
            }
            else
            {
                current = current.Length == 0 ? paragraph : current + "\n\n" + paragraph;
            }
        }

        if (current.Length > 0) pieces.Add(current);
        return pieces;
    }

    public static bool IsNavigation(string heading) =>
        NavigationHeadings.Contains(heading.Split(" > ")[^1].Trim().ToLowerInvariant());

    public static List<Chunk> ChunkFile(string path)
    {
        return ChunkText(Path.GetFileName(path), System.IO.File.ReadAllText(path, Encoding.UTF8));
    }

    public static List<Chunk> ChunkText(string name, string markdown)
    {
        var chunks = new List<Chunk>();
        foreach (var (heading, body) in SplitByHeadings(markdown))
        {
            if (IsNavigation(heading)) continue;
            foreach (var piece in CapWithOverlap(body))
                chunks.Add(new Chunk($"{name}#{chunks.Count}", name, heading, piece, Injection().IsMatch(piece)));
        }

        foreach (var group in chunks.Index().GroupBy(item => item.Item.Source).Where(g => g.Count() > 1))
        {
            int part = 0;
            foreach (var (i, chunk) in group)
                chunks[i] = chunk with { Part = ++part };
        }
        return chunks;
    }

    public static List<Chunk> ChunkCorpus(string docsDir) =>
        Directory.GetFiles(docsDir, "*.md").OrderBy(Path.GetFileName, StringComparer.Ordinal).SelectMany(ChunkFile).ToList();

    public static string TextForEmbedding(Chunk chunk) => $"{chunk.Heading}\n{chunk.Text}";
}
