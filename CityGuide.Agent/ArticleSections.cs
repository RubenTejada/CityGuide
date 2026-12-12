using System.Text.RegularExpressions;

namespace CityGuide.Agent;

/// <summary>
/// Taking one recommendation out of an article's body. The daily article lays every
/// recommendation out the same way — a "## " heading, the picture, the paragraph and a
/// link to the node's page ("[Ver el evento](/santo-domingo/eventos/…)") — so the link is
/// what identifies the block, and the block runs from the heading above it to the link.
/// It exists for content that turns out not to be real: the seeded "Romeo Santos:
/// Fórmula Tour" was recommended by five articles before anyone noticed there was no
/// such show, and recycling the event left each of them pointing at a 404.
/// </summary>
public static partial class ArticleSections
{
    /// <summary>What a removal took out: the body without the block, the block's heading
    /// and the picture it carried (which may be the article's cover).</summary>
    public sealed record Removal(string Body, string Heading, string? Image);

    /// <summary>
    /// The body with every block that links to one of <paramref name="paths"/> removed,
    /// one <see cref="Removal"/> per block, in order; empty when none links there. A link
    /// matches with or without its trailing slash. A link with no "## " heading above it
    /// is not a recommendation block and is left for a person to edit.
    /// </summary>
    public static IReadOnlyList<Removal> Drop(string body, IReadOnlyCollection<string> paths)
    {
        var targets = paths.Select(p => p.TrimEnd('/')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var removals = new List<Removal>();
        List<string> lines = [.. body.ReplaceLineEndings("\n").Split('\n')];
        for (int i = 0; i < lines.Count; i++)
        {
            if (!Links().Matches(lines[i]).Any(m => targets.Contains(m.Groups[1].Value.TrimEnd('/'))))
            {
                continue;
            }

            int heading = lines.FindLastIndex(i, line => line.StartsWith("## ", StringComparison.Ordinal));
            if (heading < 0)
            {
                continue;
            }

            string? image = lines.Skip(heading).Take(i - heading + 1)
                .Select(line => Image().Match(line))
                .FirstOrDefault(m => m.Success)?.Groups[1].Value;
            int end = i + 1;
            while (end < lines.Count && lines[end].Trim().Length == 0)
            {
                end++;
            }

            string title = lines[heading][3..].Trim();
            lines.RemoveRange(heading, end - heading);
            removals.Add(new Removal(string.Join('\n', lines).Trim(), title, image));
            i = heading - 1;
        }

        return removals;
    }

    /// <summary>The first picture the body still shows, which is what becomes the cover
    /// when the one it had was the block taken out.</summary>
    public static string? FirstImage(string body) =>
        Image().Match(body) is { Success: true } m ? m.Groups[1].Value : null;

    [GeneratedRegex(@"\]\(([^)\s]+)\)")]
    private static partial Regex Links();

    [GeneratedRegex(@"!\[[^\]]*\]\(([^)\s]+)\)")]
    private static partial Regex Image();
}
