using System.Net;
using System.Text;
using System.Text.Json;
using KnowledgeBank.Data;
using KnowledgeBank.IntegrationTests.Infrastructure;
using KnowledgeBank.Models;
using KnowledgeBank.Models.Chat;
using KnowledgeBank.Services.AI;
using Microsoft.Extensions.DependencyInjection;

namespace KnowledgeBank.IntegrationTests;

/// <summary>
/// read_library_item reads a resource's stored full text in pieces. It follows the same scope as the other tools: a
/// project chat with Library off only reads the project's resources, and trashed resources are never read.
/// </summary>
[Collection(KennisbankCollection.Name)]
public class ChatReadLibraryItemTests(KennisbankFixture fixture)
{
    [Fact]
    public async Task AProjectResource_IsRead_AndOneOutsideTheProjectOnlyWithLibraryOn()
    {
        var (creator, _) = await fixture.LoginAsNewUserAsync();
        HttpClient admin = await fixture.LoginAsAdminAsync();
        Guid typeId = await admin.CreateResourceTypeAsync();
        Guid rootId = await creator.CreateProjectAsync();

        Guid inProject = await CreateResourceWithTextAsync(admin, typeId, "In the project");
        await Api.EnsureAsync(await creator.PostAsync($"/projects/{rootId}/items/{inProject}", null), HttpStatusCode.NoContent);
        Guid outside = await CreateResourceWithTextAsync(admin, typeId, "Outside the project");

        string read = await ReadAsync(rootId, inProject, includeLibrary: false);
        Assert.Contains($"Cite as: [SRC:{inProject}]", read);
        Assert.Contains("Pages 1-2 of 2.", read);
        Assert.Contains("[p. 2]\nIn the project, page 2.", read);

        Assert.StartsWith("Error: this resource isn't in this project", await ReadAsync(rootId, outside, includeLibrary: false));
        Assert.Contains("Outside the project, page 1.", await ReadAsync(rootId, outside, includeLibrary: true));
        Assert.Contains("Outside the project, page 1.", await ReadAsync(projectId: null, outside, includeLibrary: false));
    }

    [Fact]
    public async Task TheArguments_PickThePart_ThatIsRead()
    {
        HttpClient admin = await fixture.LoginAsAdminAsync();
        Guid typeId = await admin.CreateResourceTypeAsync();
        Guid id = await CreateResourceWithTextAsync(admin, typeId, "Paged");

        string page = await ReadAsync(null, id, false, new { id, pages = "2" });
        Assert.Contains("Page 2 of 2.", page);
        Assert.DoesNotContain("page 1.", page);

        string lines = await ReadAsync(null, id, false, new { id, offset = 1, limit = 1 });
        Assert.Contains("Lines 1-1 of 3, page 1.", lines);
        Assert.Contains("1: Paged, page 1.", lines);
        Assert.EndsWith("Continue with offset 2.", lines);

        Assert.StartsWith("Error: this document has pages 1-2", await ReadAsync(null, id, false, new { id, pages = "7" }));
    }

    [Fact]
    public async Task ATrashedResource_IsNeverRead()
    {
        var (creator, _) = await fixture.LoginAsNewUserAsync();
        HttpClient admin = await fixture.LoginAsAdminAsync();
        Guid typeId = await admin.CreateResourceTypeAsync();
        Guid rootId = await creator.CreateProjectAsync();

        Guid trashed = await CreateResourceWithTextAsync(admin, typeId, "Trashed");
        await Api.EnsureAsync(await creator.PostAsync($"/projects/{rootId}/items/{trashed}", null), HttpStatusCode.NoContent);
        await Api.EnsureAsync(await admin.PatchAsync($"/resources/{trashed}/trash", null), HttpStatusCode.NoContent);

        Assert.StartsWith("Error: resource not found", await ReadAsync(rootId, trashed, includeLibrary: true));
        Assert.StartsWith("Error: resource not found", await ReadAsync(null, trashed, includeLibrary: false));
    }

    [Fact]
    public async Task OnlyResourcesWithAStoredText_CanBeRead()
    {
        HttpClient admin = await fixture.LoginAsAdminAsync();
        Guid typeId = await admin.CreateResourceTypeAsync();
        Guid withoutText = await admin.CreateResourceAsync(typeId);
        Guid personId = await admin.CreatePersonAsync();

        Assert.StartsWith("This resource has no stored text", await ReadAsync(null, withoutText, false));
        Assert.StartsWith("Error: resource not found. Only resources", await ReadAsync(null, personId, false));
        Assert.StartsWith("Error: resource not found", await ReadAsync(null, Guid.NewGuid(), false));
        Assert.Equal("Error: invalid or missing id", await ReadAsync(null, Guid.Empty, false, new { id = "not-a-guid" }));
    }

    /// <summary>A resource whose stored text has two pages: "{label}, page 1." and "{label}, page 2.\nMore on page 2."</summary>
    private async Task<Guid> CreateResourceWithTextAsync(HttpClient admin, Guid typeId, string label)
    {
        Guid id = await admin.CreateResourceAsync(typeId);

        // Indexing replaces the stored text, so it's added once that's done
        await fixture.WaitForEmbeddingAsync(id);

        string page1 = $"{label}, page 1.\n";
        string text = new StringBuilder(page1).Append($"{label}, page 2.\nMore on page 2.").ToString();

        using IServiceScope scope = fixture.Services.CreateScope();
        DatabaseContext db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
        db.ResourceTexts.Add(new ResourceText { ResourceId = id, Text = text, PageStarts = [0, page1.Length], ExtractedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();

        return id;
    }

    private async Task<string> ReadAsync(Guid? projectId, Guid id, bool includeLibrary, object? args = null)
    {
        using IServiceScope scope = fixture.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ChatToolExecutor>().ExecuteAsync(
            new MistralToolCall("call-1", "read_library_item", JsonSerializer.Serialize(args ?? new { id })),
            "Test question",
            new ChatToolContext(Guid.NewGuid(), Guid.NewGuid().ToString(), IsOwner: false, projectId, "test-connection", includeLibrary),
            CancellationToken.None);
    }
}
