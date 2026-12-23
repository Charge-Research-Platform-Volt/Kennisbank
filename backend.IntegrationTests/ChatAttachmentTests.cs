using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using KnowledgeBank.Data;
using KnowledgeBank.IntegrationTests.Infrastructure;
using KnowledgeBank.Models;
using KnowledgeBank.Models.Chat;
using KnowledgeBank.Services.AI;
using KnowledgeBank.Tests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace KnowledgeBank.IntegrationTests;

/// <summary>
/// Every chat attachment keeps its full text, with where each page or slide starts, whatever its size. Attachments up
/// to <see cref="MessageAttachmentService.MaxInlineAttachmentTokens"/> go into the conversation whole; larger ones
/// are also indexed for search. No description is generated anymore
/// </summary>
[Collection(KennisbankCollection.Name)]
public class ChatAttachmentTests(KennisbankFixture fixture)
{
    [Fact]
    public async Task ASmallFile_KeepsItsText_AndIsNotChunked()
    {
        string text = "Heat networks in social housing.\n\nThe pilot ran in three cities.";

        MessageAttachment attachment = await AttachAsync("notes.txt", Encoding.UTF8.GetBytes(text));

        Assert.Equal(text, attachment.ExtractedText!.Trim());
        Assert.False(attachment.IsChunked);
        Assert.Null(attachment.PageStarts);
        Assert.Null(attachment.Description);
    }

    [Fact]
    public async Task AFileOverTheInlineLimit_KeepsItsFullText_AndIsSearchable()
    {
        // ~3 characters a token, so this is just over the limit
        string marker = "geothermal" + Guid.NewGuid().ToString("N")[..8];
        string paragraph = $"This paragraph is about {marker} and district heating in older neighbourhoods. ";
        string text = string.Concat(Enumerable.Repeat(paragraph + "\n\n", MessageAttachmentService.MaxInlineAttachmentTokens * 3 / paragraph.Length + 10));

        MessageAttachment attachment = await AttachAsync("report.txt", Encoding.UTF8.GetBytes(text));

        Assert.True(attachment.IsChunked);
        Assert.Equal(text.Trim(), attachment.ExtractedText!.Trim());
        Assert.Null(attachment.Description);

        // Meilisearch indexes asynchronously
        string found = "";
        await Api.WaitUntilAsync(async () =>
        {
            found = await RunToolAsync(attachment, "search_attachment_content", new { attachmentId = attachment.Id, query = marker });
            return found.Contains(marker);
        }, "the attachment's chunks to become searchable");

        Assert.StartsWith($"Cite as: [ATTACH:{attachment.Id}]", found);
    }

    [Fact]
    public async Task Slides_KeepWhereEachSlideStarts()
    {
        byte[] pptx = TestDocuments.Pptx(
            new TestDocuments.Slide(TestDocuments.Shape("title", "First slide")),
            new TestDocuments.Slide(TestDocuments.Shape("title", "Second slide")),
            new TestDocuments.Slide(TestDocuments.Shape("title", "Third slide")));

        MessageAttachment attachment = await AttachAsync("deck.pptx", pptx);

        int[] starts = attachment.PageStarts!;
        Assert.Equal(3, starts.Length);
        Assert.Equal(0, starts[0]);
        Assert.Contains("Second slide", attachment.ExtractedText![starts[1]..starts[2]]);
        Assert.Contains("Third slide", attachment.ExtractedText[starts[2]..]);
    }

    [Fact]
    public async Task APdf_GoesThroughOcr_FromAStreamThatCantSeek_AndKeepsItsPages()
    {
        // Storage downloads can't seek (S3, and the test storage like it); OCR must cope with that
        fixture.Ai.OcrPages = ["# Heat networks\n\nThe first page.", "The second page.", "The third page."];
        try
        {
            MessageAttachment attachment = await AttachAsync("scan_0012.pdf", "%PDF-1.4 fake"u8.ToArray());

            int[] starts = attachment.PageStarts!;
            Assert.Equal(3, starts.Length);
            Assert.Contains("The second page.", attachment.ExtractedText![starts[1]..starts[2]]);
            Assert.False(attachment.IsChunked);

            string read = await RunToolAsync(attachment, "read_attachment", new { attachmentId = attachment.Id, pages = "3" });
            Assert.Contains("[p. 3]\nThe third page.", read);
        }
        finally
        {
            fixture.Ai.OcrPages = null;
        }
    }

    [Fact]
    public async Task ReadAttachment_ReadsSlidesByPage()
    {
        MessageAttachment attachment = await AttachAsync("deck.pptx", ThreeSlides());

        string read = await RunToolAsync(attachment, "read_attachment", new { attachmentId = attachment.Id, pages = "2" });

        Assert.StartsWith($"deck.pptx\nCite as: [ATTACH:{attachment.Id}]\nPage 2 of 3.", read);
        Assert.Contains("[p. 2]", read);
        Assert.Contains("Second slide", read);
        Assert.DoesNotContain("Third slide", read);
    }

    [Fact]
    public async Task ReadAttachment_ReadsTextWithoutPagesByLines()
    {
        MessageAttachment attachment = await AttachAsync("notes.txt", Encoding.UTF8.GetBytes("Line one\nLine two\nLine three\nLine four"));

        string read = await RunToolAsync(attachment, "read_attachment", new { attachmentId = attachment.Id, offset = 2, limit = 2 });

        Assert.Contains("Lines 2-3 of 4.", read);
        Assert.Contains("2: Line two\n3: Line three", read);
        Assert.EndsWith("Continue with offset 4.", read);
    }

    [Fact]
    public async Task SearchPassages_OfALargeFile_SayWhereTheyAre()
    {
        string marker = "aquifer" + Guid.NewGuid().ToString("N")[..8];
        string filler = string.Concat(Enumerable.Repeat("Background on district heating in older neighbourhoods.\n\n", MessageAttachmentService.MaxInlineAttachmentTokens * 3 / 55 + 10));
        string text = $"# Heat report\n\n{filler}## Storage\n\nThe {marker} stores summer heat for winter.\n\n{filler}";

        MessageAttachment attachment = await AttachAsync("heat.txt", Encoding.UTF8.GetBytes(text));
        Assert.True(attachment.IsChunked);

        string found = "";
        await Api.WaitUntilAsync(async () =>
        {
            found = await RunToolAsync(attachment, "search_attachment_content", new { attachmentId = attachment.Id, query = marker });
            return found.Contains(marker);
        }, "the attachment's chunks to become searchable");

        // A slice of the stored text with its lines and section, not the chunk with its "Document:" context line. Which
        // section depends on whether the top hit is the chunk before or after the heading (they overlap)
        Assert.Matches(@"\(lines? \d+(-\d+)?, section ""(Heat report|Storage)""\)", found);
        Assert.DoesNotContain("Document: heat.txt", found);
    }

    [Fact]
    public async Task AnAttachmentFromAnotherChat_OrRemovedFromThisOne_IsNotReachable()
    {
        MessageAttachment attachment = await AttachAsync("notes.txt", Encoding.UTF8.GetBytes("Private notes"));

        Assert.StartsWith("Error: attachment not found in this chat", await RunToolAsync(attachment, "read_attachment", new { attachmentId = attachment.Id }, chatId: Guid.NewGuid()));
        Assert.StartsWith("Error: attachment not found in this chat", await RunToolAsync(attachment, "search_attachment_content", new { attachmentId = attachment.Id, query = "notes" }, chatId: Guid.NewGuid()));

        using (IServiceScope scope = fixture.Services.CreateScope())
            Assert.True(await scope.ServiceProvider.GetRequiredService<MessageAttachmentService>().DetachAttachmentAsync(attachment.ChatId, attachment.Id));

        Assert.StartsWith("Error: attachment not found in this chat", await RunToolAsync(attachment, "read_attachment", new { attachmentId = attachment.Id }));
        Assert.StartsWith("Error: attachment not found in this chat", await RunToolAsync(attachment, "search_attachment_content", new { attachmentId = attachment.Id, query = "notes" }));
    }

    [Fact]
    public async Task AnAttachmentFromBeforeTextsWereKept_PointsToSearch()
    {
        var (_, userId) = await fixture.LoginAsNewUserAsync();
        MessageAttachment old = new()
        {
            Id = Guid.NewGuid(),
            ChatId = await CreateChatAsync(userId),
            FileName = "old.pdf",
            Extension = ".pdf",
            ExtractedText = null,
            IsChunked = true,
            CreatedOn = DateTime.UtcNow
        };
        using (IServiceScope scope = fixture.Services.CreateScope())
        {
            DatabaseContext db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
            db.MessageAttachments.Add(old);
            await db.SaveChangesAsync();
        }

        string read = await RunToolAsync(old, "read_attachment", new { attachmentId = old.Id });

        Assert.Contains("isn't stored", read);
        Assert.Contains("search_attachment_content", read);
    }

    private static byte[] ThreeSlides() => TestDocuments.Pptx(
        new TestDocuments.Slide(TestDocuments.Shape("title", "First slide")),
        new TestDocuments.Slide(TestDocuments.Shape("title", "Second slide")),
        new TestDocuments.Slide(TestDocuments.Shape("title", "Third slide")));

    private async Task<MessageAttachment> AttachAsync(string fileName, byte[] content)
    {
        var (client, userId) = await fixture.LoginAsNewUserAsync();
        Guid chatId = await CreateChatAsync(userId);
        string objectName = await client.UploadFileAsync(fileName, content);

        HttpResponseMessage response = await client.PostAsJsonAsync($"/chats/{chatId}/attachments", new { objectName, fileName });
        await Api.EnsureAsync(response, HttpStatusCode.OK);
        Guid id = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        using IServiceScope scope = fixture.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<DatabaseContext>().MessageAttachments.AsNoTracking().SingleAsync(a => a.Id == id);
    }

    /// <summary>Runs a tool in the attachment's own chat, or in <paramref name="chatId"/> when given</summary>
    private async Task<string> RunToolAsync(MessageAttachment attachment, string tool, object args, Guid? chatId = null)
    {
        using IServiceScope scope = fixture.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ChatToolExecutor>().ExecuteAsync(
            new MistralToolCall("call-1", tool, JsonSerializer.Serialize(args)),
            "Test question",
            new ChatToolContext(chatId ?? attachment.ChatId, Guid.NewGuid().ToString(), IsOwner: false, null, "test-connection"),
            CancellationToken.None);
    }

    // Chats are normally created over SignalR when the first message is sent; create one directly instead
    private async Task<Guid> CreateChatAsync(Guid userId)
    {
        using IServiceScope scope = fixture.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ChatService>()
            .CreateChatAsync(new ChatsCreateDto { UserId = userId, Title = "Attachment chat", ProjectId = null });
    }
}
