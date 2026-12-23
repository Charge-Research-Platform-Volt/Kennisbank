using System.Text;
using System.Text.RegularExpressions;
using KnowledgeBank.Services.AI;

namespace KnowledgeBank.Tests.AI;

/// <summary>
/// The chat reads long documents in pieces: by pages when the text has them, otherwise by lines. Each piece stays
/// within the caps and says where to continue, and following those directions reads every line exactly once
/// </summary>
public class DocumentReaderTests
{
    private const string Title = "Report";
    private const string Cite = "Cite as: [SRC:x]";

    private static string Read(string text, int[]? pageStarts = null, string? pages = null, int? offset = null, int? limit = null)
        => DocumentReader.Read(Title, Cite, text, pageStarts, pages, offset, limit);

    // Line n is "L00001 xxx..." of 100 characters with its line break; the tag makes every line findable in a piece
    private static string Line(int n, int length = 99) => $"L{n:D5} {new string('x', Math.Max(0, length - 7))}";
    private static string Lines(int count) => string.Concat(Enumerable.Range(1, count).Select(n => Line(n) + "\n"));

    /// <summary>A text whose page p holds linesPerPage[p - 1] lines, with the page starts</summary>
    private static (string Text, int[] PageStarts) Paged(params int[] linesPerPage)
    {
        StringBuilder sb = new();
        List<int> pageStarts = [];
        int n = 1;
        foreach (int lines in linesPerPage)
        {
            pageStarts.Add(sb.Length);
            for (int i = 0; i < lines; i++) sb.Append(Line(n++)).Append('\n');
        }

        return (sb.ToString(), [.. pageStarts]);
    }

    private static int[] Tags(string piece) => [.. Regex.Matches(piece, @"\bL(\d{5})\b").Select(m => int.Parse(m.Groups[1].Value))];

    // ---- Lines

    [Fact]
    public void AShortTextWithoutPages_ComesBackWholeWithLineNumbers()
    {
        string read = Read("# Intro\n\nFirst line.\nSecond line.");

        Assert.Equal($"{Title}\n{Cite}\nLines 1-4 of 4.\n\n1: # Intro\n\n3: First line.\n4: Second line.", read);
    }

    [Fact]
    public void OffsetAndLimit_ReadJustThoseLines_AndSayWhereToContinue()
    {
        string read = Read(Lines(10), offset: 3, limit: 2);

        Assert.Contains("Lines 3-4 of 10.", read);
        Assert.Equal([3, 4], Tags(read));
        Assert.Contains($"3: {Line(3)}", read);
        Assert.EndsWith("Continue with offset 5.", read);
    }

    [Fact]
    public void ALimitPastTheEnd_StopsAtTheLastLine_WithoutAContinue()
    {
        string read = Read(Lines(10), offset: 8, limit: 50);

        Assert.Contains("Lines 8-10 of 10.", read);
        Assert.DoesNotContain("Continue", read);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    [InlineData(11)]
    public void AnOffsetOutsideTheText_IsAnError(int offset)
        => Assert.Equal("Error: this document has lines 1-10", Read(Lines(10), offset: offset));

    [Fact]
    public void ALongText_IsReadInWholeLinesUpToTheCharacterCap()
    {
        // 100 characters a line: 750 lines fill the 75k cap exactly
        string read = Read(Lines(2000));

        Assert.Contains("Lines 1-750 of 2000.", read);
        Assert.Equal(Enumerable.Range(1, 750), Tags(read));
        Assert.EndsWith("Continue with offset 751.", read);
    }

    [Fact]
    public void ASingleLineLongerThanOneRead_IsCutOffAtAWordBreak()
    {
        string text = string.Join(" ", Enumerable.Repeat("word", 30_000));

        string read = Read(text);

        Assert.Contains("Lines 1-1 of 1.", read);
        Assert.EndsWith("Line 1 is longer than one read and is cut off here.", read);
        Assert.Contains("1: word word", read);
        Assert.DoesNotContain("wor\n", read);
    }

    // ---- Outline

    private static string WithHeadings(int headingCount, int linesBetween)
    {
        StringBuilder sb = new();
        for (int h = 1; h <= headingCount; h++)
        {
            sb.Append(h % 2 == 1 ? $"# Chapter {h}\n" : $"## Section {h}\n");
            for (int i = 0; i < linesBetween; i++) sb.Append(new string('x', 99)).Append('\n');
        }

        return sb.ToString();
    }

    [Fact]
    public void TheFirstReadOfALongText_StartsWithAnOutlineOfItsHeadings_WithTheirLines()
    {
        // Each heading takes one line and is followed by 200
        string read = Read(WithHeadings(10, 200));

        Assert.Contains("Too long for one read. Outline (10 headings):", read);
        Assert.Contains("\n- Chapter 1 (line 1)\n  - Section 2 (line 202)\n- Chapter 3 (line 403)\n", read);
        Assert.True(read.IndexOf("Outline", StringComparison.Ordinal) < read.IndexOf("Lines 1-", StringComparison.Ordinal));
    }

    [Fact]
    public void TheOutline_ShowsPagesWhenTheTextHasThem()
    {
        string text = WithHeadings(4, 300);
        int[] pageStarts = [0, text.IndexOf("## Section 2", StringComparison.Ordinal), text.IndexOf("# Chapter 3", StringComparison.Ordinal)];

        string read = Read(text, pageStarts);

        Assert.Contains("- Chapter 1 (p. 1)\n  - Section 2 (p. 2)\n- Chapter 3 (p. 3)\n  - Section 4 (p. 3)\n", read);
    }

    [Fact]
    public void TheOutline_ListsEveryHeadingThatFits_SoLaterChaptersArentCutOff()
    {
        // Like a regulation with 13 chapters and two headings per article: hundreds of short headings
        string read = Read(WithHeadings(300, 3));

        Assert.Contains("Outline (300 headings):", read);
        Assert.Contains("- Chapter 299 (", read);
        Assert.Contains("  - Section 300 (", read);
        Assert.DoesNotContain("more headings", read);
    }

    [Fact]
    public void TheOutline_StopsAtItsShareOfTheRead_AndSaysHowManyAreLeft()
    {
        string read = Read(WithHeadings(3000, 2));

        int start = read.IndexOf("Outline (3000 headings):", StringComparison.Ordinal);
        int end = read.IndexOf("\nLines 1-", StringComparison.Ordinal);
        string outline = read[start..end];
        int shown = outline.Split('\n').Count(l => l.TrimStart().StartsWith("- "));

        Assert.InRange(outline.Length, 15_000, 21_000);
        Assert.Contains($"... and {3000 - shown} more headings", outline);
    }

    [Fact]
    public void TheOutline_CountsTowardTheCap_SoAFirstReadIsNoLargerThanAnyOther()
    {
        string withOutline = Read(WithHeadings(3000, 2));
        string withoutOutline = Read(WithHeadings(3000, 2), offset: 1);

        // The same text, read from its first line: the outline takes the place of part of the content
        Assert.Contains("Outline", withOutline);
        Assert.InRange(withOutline.Length, withoutOutline.Length - 2_000, withoutOutline.Length + 2_000);
    }

    [Fact]
    public void ThereIsNoOutline_ForAShortText_AReadThatPicksItsPart_OrATextWithoutHeadings()
    {
        Assert.DoesNotContain("Outline", Read(WithHeadings(3, 5)));
        Assert.DoesNotContain("Outline", Read(WithHeadings(10, 200), offset: 1));
        (string text, int[] pageStarts) = Paged(400, 400, 400);
        Assert.DoesNotContain("Outline", Read(WithHeadings(10, 200).Replace("#", "*"), pageStarts: null));
        Assert.DoesNotContain("Outline", Read(text, pageStarts, pages: "1-3"));
    }

    // ---- Pages

    [Fact]
    public void APagedText_IsReadByPagesWithPageMarkers()
    {
        (string text, int[] pageStarts) = Paged(3, 3, 3);

        string read = Read(text, pageStarts);

        Assert.StartsWith($"{Title}\n{Cite}\nPages 1-3 of 3.\n\n[p. 1]\n{Line(1)}\n{Line(2)}\n{Line(3)}\n\n[p. 2]\n{Line(4)}", read);
        Assert.Equal(Enumerable.Range(1, 9), Tags(read));
        Assert.DoesNotContain("Continue", read);
        Assert.DoesNotContain("1: ", read);
    }

    [Theory]
    [InlineData("4", "Page 4 of 10.", 4, 4)]
    [InlineData("3-5", "Pages 3-5 of 10.", 3, 5)]
    [InlineData(" 3 – 5 ", "Pages 3-5 of 10.", 3, 5)]
    [InlineData("8-99", "Pages 8-10 of 10.", 8, 10)]
    public void APageRange_ReadsJustThosePages(string pages, string header, int from, int to)
    {
        (string text, int[] pageStarts) = Paged(Enumerable.Repeat(2, 10).ToArray());

        string read = Read(text, pageStarts, pages);

        Assert.Contains(header, read);
        Assert.Equal(Enumerable.Range(2 * from - 1, 2 * (to - from + 1)), Tags(read));
        Assert.Contains($"[p. {from}]", read);
        Assert.DoesNotContain($"[p. {to + 1}]", read);
    }

    [Theory]
    [InlineData("abc", "Error: pages must look like \"12\" or \"12-20\"")]
    [InlineData("1,3", "Error: pages must look like \"12\" or \"12-20\"")]
    [InlineData("0", "Error: this document has pages 1-10")]
    [InlineData("11", "Error: this document has pages 1-10")]
    [InlineData("5-3", "Error: this document has pages 1-10")]
    public void ABadPageRange_IsAnError(string pages, string error)
    {
        (string text, int[] pageStarts) = Paged(Enumerable.Repeat(2, 10).ToArray());

        Assert.Equal(error, Read(text, pageStarts, pages));
    }

    [Fact]
    public void PagesOnATextWithoutPages_IsAnError()
        => Assert.Equal("Error: this document has no pages. Read it by lines with offset and limit", Read(Lines(10), pages: "1"));

    [Fact]
    public void AtMost20PagesAreRead()
    {
        (string text, int[] pageStarts) = Paged(Enumerable.Repeat(2, 45).ToArray());

        string first = Read(text, pageStarts);
        string second = Read(text, pageStarts, "21-40");
        string third = Read(text, pageStarts, "41-60");

        Assert.Contains("Pages 1-20 of 45.", first);
        Assert.EndsWith("Continue with pages \"21-40\".", first);
        Assert.EndsWith("Continue with pages \"41-45\".", second);
        Assert.Contains("Pages 41-45 of 45.", third);
        Assert.DoesNotContain("Continue", third);
    }

    [Fact]
    public void PagesAreReadWholeUpToTheCharacterCap()
    {
        // 100 lines of 100 characters: 10k a page, so 7 pages fit 75k
        (string text, int[] pageStarts) = Paged(Enumerable.Repeat(100, 30).ToArray());

        string read = Read(text, pageStarts, "1-20");

        Assert.Contains("Pages 1-7 of 30.", read);
        Assert.Equal(Enumerable.Range(1, 700), Tags(read));
        Assert.EndsWith("Continue with pages \"8-27\".", read);
    }

    [Fact]
    public void APageLongerThanOneRead_IsCutOff_AndReadOnByLines()
    {
        // Page 1 is 100k characters
        (string text, int[] pageStarts) = Paged(1000, 5);

        string read = Read(text, pageStarts, "1");
        string next = Read(text, pageStarts, offset: 751);

        Assert.Contains("Page 1 of 2.", read);
        Assert.Equal(Enumerable.Range(1, 750), Tags(read));
        Assert.EndsWith("Page 1 is longer than one read and is cut off here. Continue with offset 751.", read);
        Assert.Contains("Lines 751-1005 of 1005, pages 1-2.", next);
        Assert.Equal(Enumerable.Range(751, 255), Tags(next));
    }

    [Fact]
    public void PagesWithoutText_AreLeftOut()
    {
        // Page 2 has no text, so it starts where page 3 does
        (string text, int[] pageStarts) = Paged(2, 0, 2);

        string read = Read(text, pageStarts);

        Assert.Contains("Pages 1-3 of 3.", read);
        Assert.Contains("[p. 1]", read);
        Assert.DoesNotContain("[p. 2]", read);
        Assert.Contains("[p. 3]", read);
    }

    [Fact]
    public void ReadingAPagedTextByLines_MarksWhereEachPageStarts()
    {
        (string text, int[] pageStarts) = Paged(3, 3, 3);

        string read = Read(text, pageStarts, offset: 2, limit: 4);

        Assert.Contains("Lines 2-5 of 9, pages 1-2.", read);
        Assert.Contains($"[p. 1]\n2: {Line(2)}\n3: {Line(3)}\n[p. 2]\n4: {Line(4)}\n5: {Line(5)}", read);
    }

    [Fact]
    public void AnOffset_WinsOverPages()
    {
        (string text, int[] pageStarts) = Paged(3, 3, 3);

        Assert.Contains("Lines 7-9 of 9, page 3.", Read(text, pageStarts, pages: "1", offset: 7));
    }

    // ---- Reading through

    /// <summary>Follows each piece's "Continue with ..." until the end, as the model would</summary>
    private static List<string> ReadThrough(string text, int[]? pageStarts)
    {
        List<string> pieces = [];
        string? pages = null;
        int? offset = null;

        while (true)
        {
            string piece = Read(text, pageStarts, pages, offset);
            Assert.DoesNotContain("Error", piece);
            pieces.Add(piece);
            Assert.True(pieces.Count < 1000, "reading never ended");

            Match next = Regex.Match(piece, @"Continue with (?:pages ""(\d+-\d+)""|offset (\d+))\.$");
            if (!next.Success) return pieces;

            (pages, offset) = next.Groups[1].Success ? (next.Groups[1].Value, (int?)null) : (null, int.Parse(next.Groups[2].Value));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void FollowingTheContinues_ReadsEveryLineExactlyOnce_WithinTheCap(int seed)
    {
        Random random = new(seed);

        // Pages from empty to well past one read, lines of varied length
        int n = 1;
        StringBuilder sb = new();
        List<int> pageStarts = [];
        for (int page = 0; page < 60; page++)
        {
            pageStarts.Add(sb.Length);
            int lines = random.Next(4) switch { 0 => 0, 1 => random.Next(1, 50), 2 => random.Next(50, 400), _ => random.Next(400, 2000) };
            for (int i = 0; i < lines; i++) sb.Append(Line(n++, random.Next(10, 200))).Append('\n');
        }

        string text = sb.ToString();
        int lineCount = n - 1;

        foreach (int[]? starts in new[] { pageStarts.ToArray(), null })
        {
            List<string> pieces = ReadThrough(text, starts);

            Assert.Equal(Enumerable.Range(1, lineCount), pieces.SelectMany(Tags));
            // The cap is on the document text; titles, headers and line numbers come on top
            Assert.All(pieces, piece => Assert.True(piece.Length < DocumentReader.MaxChars + 15_000, $"piece of {piece.Length} characters"));
        }
    }

    [Fact]
    public void LineAt_CountsLinesFromOne()
    {
        string text = "a\nb\n\nc";

        Assert.Equal(1, DocumentReader.LineAt(text, 0));
        Assert.Equal(1, DocumentReader.LineAt(text, 1));
        Assert.Equal(2, DocumentReader.LineAt(text, 2));
        Assert.Equal(4, DocumentReader.LineAt(text, 5));
        Assert.Equal(4, DocumentReader.LineAt(text, 99));
    }
}
