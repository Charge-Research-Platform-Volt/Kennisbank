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

        MessageAttachments attachment = await AttachAsync("notes.txt", Encoding.UTF8.GetBytes(text));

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

        MessageAttachments attachment = await AttachAsync("report.txt", Encoding.UTF8.GetBytes(text));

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

        MessageAttachments attachment = await AttachAsync("deck.pptx", pptx);

        int[] starts = attachment.PageStarts!;
        Assert.Equal(3, starts.Length);
        Assert.Equal(0, starts[0]);
        Assert.Contains("Second slide", attachment.ExtractedText![starts[1]..starts[2]]);
        Assert.Contains("Third slide", attachment.ExtractedText[starts[2]..]);
    }

    private async Task<MessageAttachments> AttachAsync(string fileName, byte[] content)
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

    private async Task<string> RunToolAsync(MessageAttachments attachment, string tool, object args)
    {
        using IServiceScope scope = fixture.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ChatToolExecutor>().ExecuteAsync(
            new MistralToolCall("call-1", tool, JsonSerializer.Serialize(args)),
            "Test question",
            new ChatToolContext(attachment.ChatId, Guid.NewGuid().ToString(), IsOwner: false, null, "test-connection"),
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
