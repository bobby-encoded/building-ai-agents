
using System.Text.RegularExpressions;

namespace MemorySection;

public record Skill(string Name, string Description, string Body);

public static class Skills
{
    public const string System = "You are the support agent for Ladle & Loom, a small online shop for kitchenware and home textiles.";
    public static string Folder = Path.Combine("..", "skills");

    public static List<Skill> LoadAll(string? folder = null) =>
        Directory.GetDirectories(folder ?? Folder).Order(StringComparer.Ordinal)
            .Select(d => Path.Combine(d, "SKILL.md")).Where(File.Exists)
            .Select(path =>
            {
                var parts = File.ReadAllText(path).Replace("\r\n", "\n").Split("---\n", 3);
                var fields = parts[1].Trim().Split('\n').Select(l => l.Split(": ", 2)).ToDictionary(p => p[0], p => p[1]);
                return new Skill(fields["name"], fields["description"], parts[2].Trim());
            }).ToList();

    public static string Index(List<Skill> skills) =>
        "Skills you can load with load_skill(name):\n" + string.Join("\n", skills.Select(s => $"- {s.Name}: {s.Description}"));

    static HashSet<string> Words(string text) => Regex.Matches(text.ToLowerInvariant(), "[a-z]{4,}").Select(m => m.Value).ToHashSet();

    public static int Best(string text, List<string> options)
    {
        var mine = Words(text);
        int best = -1, top = 0;
        for (var i = 0; i < options.Count; i++)
        {
            var score = Words(options[i]).Count(mine.Contains);
            if (score > top) (best, top) = (i, score);
        }
        return best;
    }

    public static Skill? Pick(string ticket, List<Skill> skills)
    {
        var i = Best(ticket, skills.Select(s => s.Description).ToList());
        return i >= 0 ? skills[i] : null;
    }

    public static string Answer(string ticket, Skill? skill)
    {
        if (skill is null) return "A person will follow up.";
        var rules = skill.Body.Split('\n').Where(l => l.StartsWith("- ")).Select(l => l[2..]).ToList();
        return $"{rules[Math.Max(Best(ticket, rules), 0)]} [{skill.Name}]";
    }

    public static (Skill? Skill, int AllInPrompt, int OnDemand) Cost(string ticket, List<Skill> skills)
    {
        var allInPrompt = Tok.Count(System + "\n\n" + string.Join("\n\n", skills.Select(s => s.Body)) + "\n\n" + ticket);
        var first = System + "\n\n" + Index(skills) + "\n\n" + ticket;
        var skill = Pick(ticket, skills);
        var onDemand = Tok.Count(first);
        if (skill is not null)
            onDemand += Tok.Count(first + $"\n\nload_skill({skill.Name})\n\n" + skill.Body);
        return (skill, allInPrompt, onDemand);
    }
}
