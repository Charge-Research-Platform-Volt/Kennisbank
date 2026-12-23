using KnowledgeBank.Models;
using KnowledgeBank.Services.AI;

namespace KnowledgeBank.Tests.AI;

/// <summary>
/// How attachments reach the model: small ones whole (with page markers), in follow-up turns too while the history
/// budget lasts, and large ones through search passages with their pages; the attachments list gives size and title
/// </summary>
public class AttachmentContextTests
{
    private static MessageAttachment Attachment(string fileName, string? text, bool isChunked = false, int[]? pageStarts = null,
        Guid? messageId = null, string? description = null) => new()
    {
        Id = Guid.NewGuid(),
        ChatId = Guid.NewGuid(),
        MessageId = messageId,
        FileName = fileName,
        Extension = Path.GetExtension(fileName),
        ExtractedText = text,
        PageStarts = pageStarts,
        IsChunked = isChunked,
        Description = description,
        CreatedOn = DateTime.UtcNow
    };

    private static Message UserMessage(string content) => new()
    {
        Id = Guid.NewGuid(),
        ChatId = Guid.NewGuid(),
        MessageRole = "User",
        Content = content,
        CreatedOn = DateTime.UtcNow
    };

    // ---- Page markers

    [Fact]
    public void WithPageMarkers_MarksWhereEachPageStarts_AndSkipsEmptyPages()
    {
        string page1 = "First page text.\n";
        string page3 = "Third page text.";
        string text = page1 + page3;

        string marked = DocumentReader.WithPageMarkers(text, [0, page1.Length, page1.Length]);

        Assert.Equal("[p. 1]\nFirst page text.\n\n[p. 3]\nThird page text.", marked);
    }

    [Fact]
    public void WithPageMarkers_KeepsTextBeforeTheFirstPage()
        => Assert.Equal("Cover\n\n[p. 1]\nBody", DocumentReader.WithPageMarkers("Cover\nBody", [6]));

    [Fact]
    public void WithPageMarkers_LeavesTextWithoutPagesUnchanged()
        => Assert.Equal("Just text\n\nmore", DocumentReader.WithPageMarkers("Just text\n\nmore", null));

    [Fact]
    public void AnInlineAttachment_CarriesItsHeaderAndPageMarkers()
    {
        MessageAttachment attachment = Attachment("deck.pptx", "Slide one\nSlide two", pageStarts: [0, 10]);

        Assert.Equal($"[Attached file: deck.pptx (id: {attachment.Id})]\n[p. 1]\nSlide one\n\n[p. 2]\nSlide two", ChatOrchestrationService.InlineAttachment(attachment));
    }

    // ---- Search passages from an attachment's text

    [Fact]
    public void Passages_FromAPlainTextWithPages_SayTheirPage()
    {
        string text = "# Report\n\nIntro on page one.\n\nResults on page two.";
        int pageTwo = text.IndexOf("Results", StringComparison.Ordinal);

        string passage = Assert.Single(SourcePassages.Build([new MatchedChunk("chunk", pageTwo, text.Length)], text, [0, pageTwo], contextChars: 0));

        Assert.Equal("(p. 2, section \"Report\")\nResults on page two.", passage);
    }

    [Fact]
    public void Passages_WithoutAStoredText_AreTheChunksAsTheyAre()
        => Assert.Equal(["old chunk"], SourcePassages.Build([new MatchedChunk("old chunk", 0, 9)], null, null));

    // ---- Attachments in the history

    [Fact]
    public void SmallAttachments_GoBackWithTheirMessage_NewestFirstWhileTheBudgetLasts()
    {
        Message first = UserMessage("Here's the old one");
        Message second = UserMessage("And the new one");
        MessageAttachment old = Attachment("old.txt", new string('o', 300), messageId: first.Id);
        MessageAttachment recent = Attachment("new.txt", new string('n', 300), messageId: second.Id);

        // 100 tokens each at ~3 characters a token; the budget fits one
        Dictionary<Guid, string> attached = ChatOrchestrationService.AttachmentsForHistory([first, second], [old, recent], budgetTokens: 150);

        Assert.StartsWith($"[Attached file: new.txt (id: {recent.Id})]\nnnn", attached[second.Id]);
        Assert.Equal($"[Attached file: old.txt (id: {old.Id}), not included here: read it with read_attachment or search it with search_attachment_content]", attached[first.Id]);
    }

    [Fact]
    public void LargeAttachments_OnlyGetAReference_AndMessagesWithoutFilesNothing()
    {
        Message withFile = UserMessage("A big report");
        Message plain = UserMessage("Thanks");
        MessageAttachment large = Attachment("report.pdf", "lots of text", isChunked: true, messageId: withFile.Id);

        Dictionary<Guid, string> attached = ChatOrchestrationService.AttachmentsForHistory([withFile, plain], [large], budgetTokens: 60_000);

        Assert.Contains("not included here: read it with read_attachment", attached[withFile.Id]);
        Assert.False(attached.ContainsKey(plain.Id));
    }

    [Fact]
    public void AttachmentsWithoutStoredText_OnlyGetAReference()
    {
        Message message = UserMessage("Old upload");

        Dictionary<Guid, string> attached = ChatOrchestrationService.AttachmentsForHistory([message], [Attachment("old.pdf", null, messageId: message.Id)], 60_000);

        Assert.Contains("not included here", attached[message.Id]);
    }

    // ---- The attachments list

    [Fact]
    public void TheList_GivesPagesAndTheDocumentsOwnTitle()
    {
        MessageAttachment scan = Attachment("scan_0012.pdf", "# Heat networks in social housing\n\nBody\n\n## Results\n\nMore", isChunked: true, pageStarts: [0, 20, 40]);

        string list = ChatOrchestrationService.BuildAttachmentsListText([scan]);

        Assert.Contains($"scan_0012.pdf (id: {scan.Id}) [large document, 3 pages]", list);
        Assert.Contains("\"Heat networks in social housing\"", list);
        Assert.Contains($"Cite as: [ATTACH:{scan.Id}]", list);
    }

    [Fact]
    public void TheList_GivesAWordCount_ForTextWithoutPages()
    {
        MessageAttachment notes = Attachment("notes.txt", string.Join(" ", Enumerable.Repeat("word", 1234)));

        Assert.Contains("[small document, ~1,234 words]", ChatOrchestrationService.BuildAttachmentsListText([notes]));
    }

    [Fact]
    public void TheList_FallsBackToAnOlderAttachmentsDescription()
    {
        MessageAttachment old = Attachment("old.pdf", null, isChunked: true, description: "Minutes of the March meeting");

        string list = ChatOrchestrationService.BuildAttachmentsListText([old]);

        Assert.Contains($"old.pdf (id: {old.Id}) [large document]", list);
        Assert.Contains("Minutes of the March meeting", list);
    }
}
