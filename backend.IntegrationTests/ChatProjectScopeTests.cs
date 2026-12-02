using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using KnowledgeBank.Data;
using KnowledgeBank.IntegrationTests.Infrastructure;
using KnowledgeBank.Models;
using KnowledgeBank.Models.Chat;
using KnowledgeBank.Services.AI;
using KnowledgeBank.Services.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace KnowledgeBank.IntegrationTests;

/// <summary>
/// Project chats belong to the root project, wherever in the tree they were started, and their tools see the whole
/// tree. They never fall back to the whole library.
/// </summary>
[Collection(KennisbankCollection.Name)]
public class ChatProjectScopeTests(KennisbankFixture fixture)
{
    [Fact]
    public async Task AChatStartedInAFolder_IsStoredOnTheRoot()
    {
        var (creator, userId) = await fixture.LoginAsNewUserAsync();
        Guid rootId = await creator.CreateProjectAsync();
        Guid subfolderId = await creator.CreateFolderAsync(await creator.CreateFolderAsync(rootId));

        Guid chatId = await CreateChatAsync(userId, subfolderId);

        using IServiceScope scope = fixture.Services.CreateScope();
        Chats chat = await scope.ServiceProvider.GetRequiredService<DatabaseContext>().Chats.SingleAsync(c => c.Id == chatId);
        Assert.Equal(rootId, chat.ProjectId);
    }

    [Fact]
    public async Task TheHistory_IsTheSameFromTheRootAndFromAFolder_AndSeparateFromTheLibrary()
    {
        var (creator, userId) = await fixture.LoginAsNewUserAsync();
        Guid rootId = await creator.CreateProjectAsync();
        Guid folderId = await creator.CreateFolderAsync(rootId);

        Guid fromRoot = await CreateChatAsync(userId, rootId);
        Guid fromFolder = await CreateChatAsync(userId, folderId);
        Guid libraryChat = await CreateChatAsync(userId, null);

        Guid[] seenFromRoot = await ChatIdsAsync(creator, $"/chats?projectId={rootId}");
        Assert.Equivalent(new[] { fromRoot, fromFolder }, seenFromRoot);
        Assert.Equivalent(seenFromRoot, await ChatIdsAsync(creator, $"/chats?projectId={folderId}"));
        Assert.Equal([libraryChat], await ChatIdsAsync(creator, "/chats"));
    }

    [Fact]
    public async Task AnUnknownProject_IsNotFound_InsteadOfListingLibraryChats()
    {
        var (creator, userId) = await fixture.LoginAsNewUserAsync();

        Assert.Equal(HttpStatusCode.NotFound, (await creator.GetAsync($"/chats?projectId={Guid.NewGuid()}")).StatusCode);
        await Assert.ThrowsAsync<ArgumentException>(() => CreateChatAsync(userId, Guid.NewGuid()));
    }

    [Fact]
    public async Task TheSearchScope_IsEveryItemInTheTree_AndNothingOutsideIt()
    {
        var (creator, _) = await fixture.LoginAsNewUserAsync();
        HttpClient admin = await fixture.LoginAsAdminAsync();
        Guid typeId = await admin.CreateResourceTypeAsync();

        Guid rootId = await creator.CreateProjectAsync();
        Guid folderId = await creator.CreateFolderAsync(rootId);
        Guid subfolderId = await creator.CreateFolderAsync(folderId);
        Guid otherProjectId = await creator.CreateProjectAsync();

        Guid inRoot = await AddNewItemAsync(creator, admin, typeId, rootId);
        Guid inSubfolder = await AddNewItemAsync(creator, admin, typeId, subfolderId);
        await AddNewItemAsync(creator, admin, typeId, otherProjectId);
        // The same item in two folders counts once
        await Api.EnsureAsync(await creator.PostAsync($"/projects/{folderId}/items/{inRoot}", null), HttpStatusCode.NoContent);

        using IServiceScope scope = fixture.Services.CreateScope();
        Guid[] scoped = await scope.ServiceProvider.GetRequiredService<ProjectService>().GetTreeItemIdsAsync(rootId);

        Assert.Equivalent(new[] { inRoot, inSubfolder }, scoped);
        Assert.Equal(scoped.Length, scoped.Distinct().Count());
    }

    [Fact]
    public async Task SearchingAProjectWithoutItems_NeverFallsBackToTheWholeLibrary()
    {
        var (creator, _) = await fixture.LoginAsNewUserAsync();
        Guid rootId = await creator.CreateProjectAsync();
        await creator.CreateFolderAsync(rootId);

        using IServiceScope scope = fixture.Services.CreateScope();
        string result = await scope.ServiceProvider.GetRequiredService<ChatToolExecutor>().ExecuteAsync(
            new MistralToolCall("call-1", "search_library", """{"query":"energy"}"""),
            "What do we know about energy?",
            new ChatToolContext(Guid.NewGuid(), Guid.NewGuid().ToString(), IsOwner: false, rootId, "test-connection"),
            CancellationToken.None);

        Assert.Equal("This project has no library items yet.", result);
    }

    [Fact]
    public async Task AResourceOutsideTheProject_IsOnlyReachable_WithLibrarySearchOn()
    {
        var (creator, _) = await fixture.LoginAsNewUserAsync();
        HttpClient admin = await fixture.LoginAsAdminAsync();
        Guid typeId = await admin.CreateResourceTypeAsync();

        Guid rootId = await creator.CreateProjectAsync();
        Guid inProject = await AddNewItemAsync(creator, admin, typeId, rootId);
        Guid outside = await admin.CreateResourceAsync(typeId);

        Assert.StartsWith("Title:", await GetResourceDetailsAsync(rootId, inProject, includeLibrary: false));
        Assert.StartsWith("Error: this resource isn't in this project", await GetResourceDetailsAsync(rootId, outside, includeLibrary: false));
        Assert.Contains("Not in this project yet", await GetResourceDetailsAsync(rootId, outside, includeLibrary: true));

        string readOutside = JsonSerializer.Serialize(new { id = outside, type = "resource", query = "anything" });
        Assert.StartsWith("Error: this resource isn't in this project", await RunToolAsync(rootId, "search_item_content", readOutside, includeLibrary: false));
    }

    [Fact]
    public async Task Search_WithLibraryOff_OnlyFindsTheProject_AndWithLibraryOn_ListsTheRestSeparately()
    {
        var (creator, _) = await fixture.LoginAsNewUserAsync();
        HttpClient admin = await fixture.LoginAsAdminAsync();
        Guid typeId = await admin.CreateResourceTypeAsync();
        string keyword = "warmtenet" + Guid.NewGuid().ToString("N")[..8];

        Guid rootId = await creator.CreateProjectAsync();
        Guid inProject = await admin.CreateResourceAsync(typeId, $"Study on {keyword}");
        await Api.EnsureAsync(await creator.PostAsync($"/projects/{rootId}/items/{inProject}", null), HttpStatusCode.NoContent);
        Guid outside = await admin.CreateResourceAsync(typeId, $"Report on {keyword}");
        await fixture.WaitForEmbeddingAsync(inProject);
        await fixture.WaitForEmbeddingAsync(outside);

        string args = JsonSerializer.Serialize(new { query = keyword });

        // Meilisearch indexes asynchronously
        string on = "";
        await Api.WaitUntilAsync(async () =>
        {
            on = await RunToolAsync(rootId, "search_library", args, includeLibrary: true);
            return on.Contains(inProject.ToString()) && on.Contains(outside.ToString());
        }, "both resources to become searchable");

        AssertSections(on, inProject, outside);

        string off = await RunToolAsync(rootId, "search_library", args, includeLibrary: false);
        Assert.Contains(inProject.ToString(), off);
        Assert.DoesNotContain(outside.ToString(), off);
        Assert.DoesNotContain("ELSEWHERE IN THE LIBRARY", off);
    }

    [Fact]
    public async Task Browse_WithLibraryOff_NeverShowsItemsOutsideTheProject_EvenWhenTheProjectIsEmpty()
    {
        var (creator, _) = await fixture.LoginAsNewUserAsync();
        HttpClient admin = await fixture.LoginAsAdminAsync();
        // browse_library resolves resource types by name, so the name must be unique to this test
        string typeName = "Brief" + Guid.NewGuid().ToString("N")[..8];
        Guid typeId = await Api.ReadGuidAsync(await admin.PutAsJsonAsync("/resource-types", new { name = typeName }));

        Guid emptyRootId = await creator.CreateProjectAsync();
        Guid rootId = await creator.CreateProjectAsync();
        Guid inProject = await AddNewItemAsync(creator, admin, typeId, await creator.CreateFolderAsync(rootId));
        Guid outside = await admin.CreateResourceAsync(typeId);

        string args = JsonSerializer.Serialize(new { resourceTypeNames = new[] { typeName } });

        // The type name is resolved through Meilisearch, which indexes asynchronously
        string on = "";
        await Api.WaitUntilAsync(async () =>
        {
            on = await RunToolAsync(rootId, "browse_library", args, includeLibrary: true);
            return on.Contains(outside.ToString());
        }, "the resource type to become resolvable");

        AssertSections(on, inProject, outside);

        string off = await RunToolAsync(rootId, "browse_library", args, includeLibrary: false);
        Assert.Contains(inProject.ToString(), off);
        Assert.DoesNotContain(outside.ToString(), off);

        // An empty id filter must match nothing, not everything
        string empty = await RunToolAsync(emptyRootId, "browse_library", args, includeLibrary: false);
        Assert.Contains("No matching resources found.", empty);
        Assert.DoesNotContain(inProject.ToString(), empty);
        Assert.DoesNotContain(outside.ToString(), empty);
    }

    [Fact]
    public async Task RelatedResourcesOutsideTheProject_AreHiddenWithLibraryOff_AndTrashedOnesAlways()
    {
        var (creator, _) = await fixture.LoginAsNewUserAsync();
        HttpClient admin = await fixture.LoginAsAdminAsync();
        Guid typeId = await admin.CreateResourceTypeAsync();
        Guid personId = await admin.CreatePersonAsync();

        Guid rootId = await creator.CreateProjectAsync();
        Guid inProject = await CreateAuthoredResourceAsync(admin, typeId, personId);
        Guid outside = await CreateAuthoredResourceAsync(admin, typeId, personId);
        Guid trashed = await CreateAuthoredResourceAsync(admin, typeId, personId);
        foreach (Guid id in new[] { inProject, trashed })
            await Api.EnsureAsync(await creator.PostAsync($"/projects/{rootId}/items/{id}", null), HttpStatusCode.NoContent);
        await Api.EnsureAsync(await admin.PatchAsync($"/resources/{trashed}/trash", null), HttpStatusCode.NoContent);

        string args = JsonSerializer.Serialize(new { id = personId, type = "person" });

        string off = await RunToolAsync(rootId, "find_related_items", args, includeLibrary: false);
        Assert.Contains($"[SRC:{inProject}]", off);
        Assert.DoesNotContain(outside.ToString(), off);
        Assert.DoesNotContain(trashed.ToString(), off);
        Assert.Contains("1 more linked resources are elsewhere in the library", off);

        string on = await RunToolAsync(rootId, "find_related_items", args, includeLibrary: true);
        Assert.Contains($"(not in this project) [SRC:{outside}]", on);
        Assert.Contains($"[SRC:{inProject}]", on);
        Assert.DoesNotContain($"(not in this project) [SRC:{inProject}]", on);
        Assert.DoesNotContain(trashed.ToString(), on);
        Assert.DoesNotContain("hidden because", on);
    }

    [Fact]
    public async Task CitedItems_SayWhetherTheyAreInTheProject_OnlyWhenAskedForAProject()
    {
        var (creator, _) = await fixture.LoginAsNewUserAsync();
        HttpClient admin = await fixture.LoginAsAdminAsync();
        Guid typeId = await admin.CreateResourceTypeAsync();

        Guid rootId = await creator.CreateProjectAsync();
        Guid inSubfolder = await AddNewItemAsync(creator, admin, typeId, await creator.CreateFolderAsync(rootId));
        Guid outside = await admin.CreateResourceAsync(typeId);
        Guid[] ids = [inSubfolder, outside];

        CitedItem[] inProject = await GetCitedItemsAsync(creator, $"/library/items?includeAuthors=true&projectId={rootId}", ids);
        Assert.True(inProject.Single(i => i.Id == inSubfolder).InProject);
        Assert.False(inProject.Single(i => i.Id == outside).InProject);

        CitedItem[] inLibrary = await GetCitedItemsAsync(creator, "/library/items?includeAuthors=true", ids);
        Assert.Equal(2, inLibrary.Length);
        Assert.All(inLibrary, i => Assert.Null(i.InProject));
    }

    private record CitedItem(Guid Id, bool? InProject);

    private static async Task<CitedItem[]> GetCitedItemsAsync(HttpClient client, string url, Guid[] ids)
    {
        HttpResponseMessage response = await client.PostAsJsonAsync(url, ids);
        await Api.EnsureAsync(response, HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<CitedItem[]>())!;
    }

    /// <summary>With library search on, the project's items come first and everything else under its own heading</summary>
    private static void AssertSections(string result, Guid inProject, Guid outside)
    {
        int project = result.IndexOf("IN THIS PROJECT:", StringComparison.Ordinal);
        int elsewhere = result.IndexOf("ELSEWHERE IN THE LIBRARY (not in this project):", StringComparison.Ordinal);
        Assert.True(project >= 0 && elsewhere > project, $"Expected a project section, then an ELSEWHERE section, in:\n{result}");
        Assert.InRange(result.IndexOf(inProject.ToString(), StringComparison.Ordinal), project, elsewhere);
        Assert.True(result.IndexOf(outside.ToString(), StringComparison.Ordinal) > elsewhere, $"{outside} isn't under ELSEWHERE in:\n{result}");
    }

    private static async Task<Guid> CreateAuthoredResourceAsync(HttpClient admin, Guid typeId, Guid authorId)
        => await Api.ReadGuidAsync(await admin.PutAsJsonAsync("/resources", new
        {
            title = Api.Unique("Authored resource"),
            typeId = typeId.ToString(),
            languageCode = "en",
            authors = new[] { new { value = authorId.ToString(), type = "person" } }
        }));

    private Task<string> GetResourceDetailsAsync(Guid rootId, Guid resourceId, bool includeLibrary)
        => RunToolAsync(rootId, "get_item_details", JsonSerializer.Serialize(new { id = resourceId, type = "resource" }), includeLibrary);

    private async Task<string> RunToolAsync(Guid rootId, string tool, string arguments, bool includeLibrary)
    {
        using IServiceScope scope = fixture.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ChatToolExecutor>().ExecuteAsync(
            new MistralToolCall("call-1", tool, arguments),
            "Test question",
            new ChatToolContext(Guid.NewGuid(), Guid.NewGuid().ToString(), IsOwner: false, rootId, "test-connection", includeLibrary),
            CancellationToken.None);
    }

    private async Task<Guid> AddNewItemAsync(HttpClient member, HttpClient admin, Guid typeId, Guid projectId)
    {
        Guid itemId = await admin.CreateResourceAsync(typeId);
        await Api.EnsureAsync(await member.PostAsync($"/projects/{projectId}/items/{itemId}", null), HttpStatusCode.NoContent);
        return itemId;
    }

    // Chats are normally created over SignalR when the first message is sent; create one directly instead
    private async Task<Guid> CreateChatAsync(Guid userId, Guid? projectId)
    {
        using IServiceScope scope = fixture.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ChatService>()
            .CreateChatAsync(new ChatsCreateDto { UserId = userId, Title = "Project chat", ProjectId = projectId });
    }

    private static async Task<Guid[]> ChatIdsAsync(HttpClient client, string url)
        => (await client.GetFromJsonAsync<Dictionary<string, JsonElement[]>>(url))!
            .Values.SelectMany(day => day).Select(c => c.GetProperty("id").GetGuid()).ToArray();
}
