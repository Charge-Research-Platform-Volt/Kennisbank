using System.Text;
using System.Text.RegularExpressions;
using KnowledgeBank.Models;

namespace KnowledgeBank.Services.AI;

/// <summary>
/// Reads a stored document text in pieces for the chat, the way coding agents read files: by pages when the text has
/// pages (PDFs, slides), otherwise by lines. A piece holds at most <see cref="MaxChars"/> and says where to continue.
/// The first read of a document too long for one piece starts with an outline of its headings, so the model can go
/// straight to the part it needs.
/// </summary>
public static class DocumentReader
{
    // ~25k tokens at the chat's estimate of 3 characters per token, outline included. Placeholders until calibration
    public const int MaxChars = 75_000;
    public const int MaxPages = 20;

    // The most of a read the outline may take: room for ~300 short headings, so a long document's later chapters
    // aren't cut off after its first few dozen headings
    private const int MaxOutlineChars = 20_000;

    private static readonly Regex PageRange = new(@"^\s*(\d+)\s*(?:[-–]\s*(\d+))?\s*$", RegexOptions.Compiled);

    /// <param name="title">Title of the document</param>
    /// <param name="citeLine">How to cite the document</param>
    /// <param name="text">Text of the document</param>
    /// <param name="pageStarts">Locations of where the pages start</param>
    /// <param name="pages">A page or page range like "12" or "12-20"; only for texts with pages</param>
    /// <param name="offset">The 1-based line to start at; works for every text and wins over pages</param>
    /// <param name="limit">The most lines to return; the character cap still applies</param>
    public static string Read(string title, string citeLine, string text, int[]? pageStarts, string? pages, int? offset, int? limit)
    {
        bool paged = pageStarts is { Length: > 0 };
        if (pages != null && offset == null && !paged)
            return "Error: this document has no pages. Read it by lines with offset and limit";

        int[] lineStarts = LineStarts(text);

        StringBuilder sb = new();
        sb.AppendLine(title);
        sb.AppendLine(citeLine);

        // The outline counts toward the cap, so a first read with one is no larger than any other
        int budget = MaxChars;
        if (pages == null && offset == null && text.Length > MaxChars)
        {
            int before = sb.Length;
            AppendOutline(sb, text, pageStarts, lineStarts);
            budget -= sb.Length - before;
        }

        string? error = offset != null || !paged
            ? ReadLines(sb, text, pageStarts, lineStarts, offset ?? 1, limit, budget)
            : ReadPages(sb, text, pageStarts!, lineStarts, pages ?? $"1-{pageStarts!.Length}", budget);

        return error ?? sb.ToString().TrimEnd();
    }

    /// <summary>
    /// The whole text with a [p. N] marker where each page starts, for a document that goes into the conversation in
    /// full: the model can then cite pages the same way as from a read. Text without pages comes back unchanged.
    /// </summary>
    public static string WithPageMarkers(string text, int[]? pageStarts) => WithPageMarkers(text, pageStarts, 0, text.Length);

    /// <summary>
    /// The same for a slice of the text: <c>text[start..end]</c>
    /// </summary>
    public static string WithPageMarkers(string text, int[]? pageStarts, int start, int end)
    {
        if (pageStarts is not { Length: > 0}) return text[start..end];

        StringBuilder sb = new();
        if (pageStarts[0] > start) sb.AppendLine(text[start..Math.Min(pageStarts[0], end)].Trim()).AppendLine();

        for (int page = 1; page <= pageStarts.Length; page++)
        {
            int from = Math.Max(pageStarts[page - 1], start);
            int to = Math.Min(PageEnd(pageStarts, page, text.Length), end);

            // Outside the slice, or a page without text: that starts where the next one does
            if (to <= from) continue;

            sb.AppendLine($"[p. {page}]");
            sb.AppendLine(text[from..to].Trim());
            sb.AppendLine();
        }

        return sb.ToString().TrimEnd();
    }

    private static string? ReadPages(StringBuilder sb, string text, int[] pageStarts, int[] lineStarts, string pages, int maxChars)
    {
        int pageCount = pageStarts.Length;
        Match range = PageRange.Match(pages);
        if (!range.Success)
            return "Error: pages must look like \"12\" or \"12-20\"";

        int from = int.Parse(range.Groups[1].Value);
        int to = range.Groups[2].Success ? int.Parse(range.Groups[2].Value) : from;
        if (from < 1 || from > pageCount || to < from)
            return $"Error: this document has pages 1-{pageCount}";
        to = Math.Min(to, pageCount);

        // Whole pages, as many as fit both caps
        int start = pageStarts[from - 1];
        int last = from;
        while (last < to && last + 1 - from < MaxPages && PageEnd(pageStarts, last + 1, text.Length) - start <= maxChars)
            last++;

        // A single page longer than one read is cut off; its lines can be read on from there
        int end = PageEnd(pageStarts, last, text.Length);
        bool cut = end - start > maxChars;
        if (cut) end = SnapBack(text, start + maxChars, start);

        sb.AppendLine(last > from ? $"Pages {from}-{last} of {pageCount}." : $"Page {from} of {pageCount}.");
        sb.AppendLine();

        for (int page = from; page <= last; page++)
        {
            int pageStart = pageStarts[page - 1];
            int pageEnd = Math.Min(PageEnd(pageStarts, page, text.Length), end);

            // Pages without text start where the next one does
            if (pageEnd <= pageStart) continue;

            sb.AppendLine($"[p. {page}]");
            sb.AppendLine(text[pageStart..pageEnd].Trim());
            sb.AppendLine();
        }

        if (cut)
            sb.AppendLine($"Page {from} is longer than one read and is cut off here. Continue with offset {LineAt(lineStarts, end) + 1}.");
        else if (last < pageCount)
            sb.AppendLine($"Continue with pages \"{last + 1}-{Math.Min(last + MaxPages, pageCount)}\".");

        return null;
    }

    private static string? ReadLines(StringBuilder sb, string text, int[]? pageStarts, int[] lineStarts, int first, int? limit, int maxChars)
    {
        int lineCount = lineStarts.Length;
        if (first < 1 || first > lineCount)
            return $"Error: this document has lines 1-{lineCount}";

        int maxLast = limit is int l && l > 0 ? Math.Min(lineCount, first + l - 1) : lineCount;
        int start = lineStarts[first - 1];
        int last = first;
        while (last < maxLast && LineEnd(lineStarts, last + 1, text.Length) - start <= maxChars)
            last++;

        // Only the first line can be longer than one read: it's cut off
        int end = LineEnd(lineStarts, last, text.Length);
        bool cut = end - start > maxChars;
        if (cut) end = SnapBack(text, start + maxChars, start);

        string pageNote = "";
        if (ResourceText.PageAt(pageStarts, start) is int firstPage)
        {
            int lastPage = ResourceText.PageAt(pageStarts, Math.Max(start, end - 1)) ?? firstPage;
            pageNote = lastPage > firstPage ? $", pages {firstPage}-{lastPage}" : $", page {firstPage}";
        }

        sb.AppendLine($"Lines {first}-{last} of {lineCount}{pageNote}.");
        sb.AppendLine();

        int? currentPage = null;
        for (int n = first; n <= last; n++)
        {
            int lineStart = lineStarts[n - 1];
            int lineEnd = Math.Min(LineEnd(lineStarts, n, text.Length), end);

            if (ResourceText.PageAt(pageStarts, lineStart) is int page && page != currentPage)
            {
                sb.AppendLine($"[p. {page}]");
                currentPage = page;
            }

            string line = text[lineStart..lineEnd].TrimEnd('\r', '\n');
            sb.AppendLine(line.Length == 0 ? "" : $"{n}: {line}");
        }

        sb.AppendLine();
        if (cut)
            sb.AppendLine($"Line {first} is longer than one read and is cut off here.");
        else if (last < lineCount)
            sb.AppendLine($"Continue with offset {last + 1}.");

        return null;
    }

    private static void AppendOutline(StringBuilder sb, string text, int[]? pageStarts, int[] lineStarts)
    {
        List<(int Position, string Heading)> headings = IngestionService.FindHeadings(text);
        if (headings.Count == 0) return;

        sb.AppendLine($"Too long for one read. Outline ({headings.Count} headings):");
        
        int start = sb.Length;
        int shown = 0;
        foreach ((int position, string heading) in headings)
        {
            int level = 0;
            while (position + level < text.Length && text[position + level] == '#') level++;

            string where = ResourceText.PageAt(pageStarts, position) is int page
                ? $"p. {page}"
                : $"line {LineAt(lineStarts, position)}";
            string line = $"{new string(' ', 2 * Math.Max(0, level - 1))}- {heading} ({where})";
            if (sb.Length - start + line.Length > MaxOutlineChars) break;

            sb.AppendLine(line);
            shown++;
        }

        if (shown < headings.Count)
            sb.AppendLine($"... and {headings.Count - shown} more headings");

        sb.AppendLine();
    }

    /// <summary>The 1-based line a position in the text falls on</summary>
    public static int LineAt(string text, int position) => text.AsSpan(0, Math.Clamp(position, 0, text.Length)).Count('\n') + 1;

    private static int LineAt(int[] lineStarts, int position)
    {
        int index = Array.BinarySearch(lineStarts, position);
        return index >= 0 ? index + 1 : ~index;
    }

    private static int[] LineStarts(string text)
    {
        List<int> starts = [0];
        for (int i = text.IndexOf('\n'); i >= 0 && i + 1 < text.Length; i = text.IndexOf('\n', i + 1))
            starts.Add(i + 1);

        return [.. starts];
    }

    private static int PageEnd(int[] pageStarts, int page, int textLength) => page < pageStarts.Length ? pageStarts[page] : textLength;
    private static int LineEnd(int[] lineStarts, int line, int textLength) => line < lineStarts.Length ? lineStarts[line] : textLength;

    /// <summary>The last paragraph break before the limit, else the last line break or space, else the limit itself</summary>
    private static int SnapBack(string text, int limit, int min)
    {
        int count = limit - min;
        int at = text.LastIndexOf("\n\n", limit - 1, count, StringComparison.Ordinal);
        if (at <= min) at = text.LastIndexOf('\n', limit - 1, count);
        if (at <= min) at = text.LastIndexOf(' ', limit - 1, count);
        return at <= min ? limit : at;
    }
}