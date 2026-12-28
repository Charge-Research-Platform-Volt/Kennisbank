using System.Text.RegularExpressions;

namespace KnowledgeBank.Services.Search;

/// <summary>
/// Recognises passages that are a list of references, footnotes or an index. They look relevant to any search on their
/// topic, but only name other works. Judged by shape (years, initials, page ranges and links between few words) and not
/// by headings like "References", so it works in every language
/// </summary>
public static partial class ReferencePassages
{
    // Measured on ~19,000 passages: finds 92% of those under a known references heading and marks 2% of the others
    private const double MinSignalsPerWord = 0.08;

    // Keeps very short passages from being marked for one or two numbers
    private const int ExtraWords = 5;

    // The context lines IngestionService.BuildContentChunks puts above a passage
    [GeneratedRegex(@"^(?:Document: [^\n]*\n)?(?:Section: [^\n]*\n)?\n")]
    private static partial Regex ContextLines();

    // Tables are full of years and ranges too
    [GeneratedRegex(@"^[ \t]*\|.*$", RegexOptions.Multiline)]
    private static partial Regex TableRow();

    [GeneratedRegex(@"(?:https?://|www\.|doi\.org|doi:)\S+", RegexOptions.IgnoreCase)]
    private static partial Regex Link();

    [GeneratedRegex(@"(?<!\d)(?:1[5-9]|20)\d\d[a-z]?(?!\d)")]
    private static partial Regex Year();

    [GeneratedRegex(@"(?<!\w)\p{Lu}\.(?=[\s,;:&\-\p{Lu}]|$)")]
    private static partial Regex Initial();

    [GeneratedRegex(@"(?<!\d)\d{1,4}\s?[-–—]\s?\d{1,4}(?!\d)")]
    private static partial Regex PageRange();

    [GeneratedRegex(@"[^\W\d_]{2,}")]
    private static partial Regex Word();

    public static bool IsReferenceList(string passage)
    {
        string text = TableRow().Replace(ContextLines().Replace(passage, ""), "");

        int links = Link().Count(text);
        text = Link().Replace(text, " ");

        int[] signals = [links, Year().Count(text), Initial().Count(text), PageRange().Count(text)];

        // One kind alone also occurs in ordinary text, such as the years in a history or the names in a list of members
        return signals.Count(s => s > 0) >= 2
            && signals.Sum() >= MinSignalsPerWord * (Word().Count(text) + ExtraWords);
    }
}