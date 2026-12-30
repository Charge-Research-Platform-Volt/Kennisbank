using System.Net;
using System.Net.Http.Json;
using KnowledgeBank.Data;
using KnowledgeBank.IntegrationTests.Infrastructure;
using KnowledgeBank.Models;
using KnowledgeBank.Services.Search;
using Meilisearch;
using Meilisearch.QueryParameters;
using Microsoft.Extensions.DependencyInjection;

namespace KnowledgeBank.IntegrationTests;

/// <summary>Library search with a search term goes through Meilisearch (hybrid keyword + vector).</summary>
[Collection(KennisbankCollection.Name)]
public class SearchTests(KennisbankFixture fixture)
{
    [Fact]
    public async Task Search_FindsTheResource_AndRespectsTagFilters()
    {
        HttpClient admin = await fixture.LoginAsAdminAsync();
        Guid typeId = await admin.CreateResourceTypeAsync();
        Guid tag = await admin.CreateTagAsync();
        Guid otherTag = await admin.CreateTagAsync();
        string keyword = "zonnepark" + Guid.NewGuid().ToString("N")[..8];
        Guid resourceId = await admin.CreateResourceAsync(typeId, $"Study on {keyword}", tag.ToString());
        await fixture.WaitForEmbeddingAsync(resourceId);

        await Api.WaitUntilAsync(async () => (await SearchAsync(admin, keyword, tag)).Items.Any(i => i.Id == resourceId), "the resource to become searchable");

        Assert.DoesNotContain((await SearchAsync(admin, keyword, otherTag)).Items, i => i.Id == resourceId);
    }

    [Theory]
    [InlineData("not-a-guid")]
    [InlineData("x\"] OR type = \"person")]
    public async Task InvalidFilterValues_DoNotBreakSearch(string invalid)
    {
        HttpClient admin = await fixture.LoginAsAdminAsync();

        HttpResponseMessage response = await admin.PostAsJsonAsync("/library", new
        {
            page = 1,
            pageSize = 10,
            search = "energy",
            filterOptions = new { tagFilter = new[] { invalid }, typeFilter = new[] { invalid }, journalFilter = new[] { invalid } }
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task DocumentsAndPersons_AreFoundInOneSearch_AndCountedPerType()
    {
        HttpClient admin = await fixture.LoginAsAdminAsync();
        string keyword = "windmolen" + Guid.NewGuid().ToString("N")[..8];
        Guid resourceId = await admin.CreateResourceAsync(await admin.CreateResourceTypeAsync(), $"Study on {keyword}");
        Guid personId = await Api.ReadGuidAsync(await admin.PutAsJsonAsync("/persons", new { name = $"Jan {keyword}" }));

        await Api.WaitUntilAsync(async () =>
        {
            LibraryResult both = await admin.BrowseLibraryAsync(new { page = 1, pageSize = 20, search = keyword });
            return both.Items.Any(i => i.Id == resourceId) && both.Items.Any(i => i.Id == personId)
                && both.TypeCounts["resource"] == 1 && both.TypeCounts["person"] == 1;
        }, "both items in one search");

        LibraryResult persons = await admin.BrowseLibraryAsync(new { page = 1, pageSize = 20, search = keyword, filterOptions = new { typeFilter = new[] { "person" } } });
        Assert.Contains(persons.Items, i => i.Id == personId);
        Assert.All(persons.Items, i => Assert.Equal("person", i.Type));

        // Pages of the merged list don't overlap
        LibraryResult first = await admin.BrowseLibraryAsync(new { page = 1, pageSize = 1, search = keyword });
        LibraryResult second = await admin.BrowseLibraryAsync(new { page = 2, pageSize = 1, search = keyword });
        Assert.NotEqual(Assert.Single(first.Items).Id, Assert.Single(second.Items).Id);
    }

    [Fact]
    public async Task LibrarySearch_LeavesOutUnrelatedDocuments_AndCountsExactly()
    {
        HttpClient admin = await fixture.LoginAsAdminAsync();
        Guid typeId = await admin.CreateResourceTypeAsync();
        string keyword = "stuwmeer" + Guid.NewGuid().ToString("N")[..8];
        Guid unrelated = await admin.CreateResourceAsync(typeId, "Annual report on bicycle lanes");
        Guid[] related = [
            await admin.CreateResourceAsync(typeId, $"First study on {keyword}"),
            await admin.CreateResourceAsync(typeId, $"Second study on {keyword}"),
            await admin.CreateResourceAsync(typeId, $"Third study on {keyword}")
        ];
        foreach (Guid id in related.Append(unrelated)) await fixture.WaitForEmbeddingAsync(id);

        Task<LibraryResult> PageAsync(int page) => admin.BrowseLibraryAsync(new { page, pageSize = 2, search = keyword });
        await Api.WaitUntilAsync(async () => (await PageAsync(1)).TotalCount == 3, "the three studies to be found, and nothing else");

        LibraryResult first = await PageAsync(1), second = await PageAsync(2);
        Assert.Equal(related.Order(), first.Items.Concat(second.Items).Select(i => i.Id).Order());
        Assert.Equal(3, second.TotalCount);
        Assert.Equal(3, first.TypeCounts["resource"]);
    }

    [Fact]
    public async Task LibrarySearch_FindsADocumentByItsMeaning_WithoutAnyOfItsWords()
    {
        HttpClient admin = await fixture.LoginAsAdminAsync();
        Guid resourceId = await admin.CreateResourceAsync(await admin.CreateResourceTypeAsync(), "Drawing citizens by lot");
        await fixture.WaitForEmbeddingAsync(resourceId);

        using IServiceScope scope = fixture.Services.CreateScope();
        LibrarySearchIndexService search = scope.ServiceProvider.GetRequiredService<LibrarySearchIndexService>();
        float[] meaning = FakeAiServer.VectorFor($"sortition {Guid.NewGuid()}");
        await search.UpdateResourceVectorAsync(resourceId, meaning);

        await Api.WaitUntilAsync(async () => (await search.SearchAsync("zxqvw", null, 1, 20, meaning)).Ids is [Guid id] && id == resourceId, "only the document with that meaning");

        var (ids, totalCount) = await search.SearchAsync("zxqvw", null, 1, 20, FakeAiServer.VectorFor("something else"));
        Assert.Empty(ids);
        Assert.Equal(0, totalCount);
    }

    [Fact]
    public async Task Document_IsFoundByAHeadingInItsText()
    {
        HttpClient admin = await fixture.LoginAsAdminAsync();
        string keyword = "getijdenenergie" + Guid.NewGuid().ToString("N")[..8];
        Guid resourceId = await admin.CreateResourceAsync(await admin.CreateResourceTypeAsync());
        await fixture.WaitForEmbeddingAsync(resourceId);

        using IServiceScope scope = fixture.Services.CreateScope();
        DatabaseContext db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
        db.ResourceTexts.Add(new ResourceText { ResourceId = resourceId, Text = $"# Introduction\n\nText\n\n## The future of {keyword}\n\nText", ExtractedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();

        LibrarySearchIndexService search = scope.ServiceProvider.GetRequiredService<LibrarySearchIndexService>();
        await search.SyncResourceAsync(resourceId);

        // Without an embedding it's keywords only, so nothing but the heading can match
        await Api.WaitUntilAsync(async () => (await search.SearchWithScoresAsync(keyword, null, 5)).Any(h => h.Id == resourceId), "the document to be found by its heading");
    }

    [Fact]
    public async Task ReferenceListPassages_CanBeFilteredOut()
    {
        ChunkSearchIndexService chunks = fixture.Services.CreateScope().ServiceProvider.GetRequiredService<ChunkSearchIndexService>();
        string parentId = Guid.NewGuid().ToString();
        ChunkSearchDocument Chunk(string text, int part) => new()
        {
            Id = Guid.NewGuid().ToString(), ParentId = parentId, ParentType = "resource", ChunkType = "ContentText", ChunkPart = part,
            ChunkText = text, Vectors = new() { ["default"] = new float[1024] }
        };
        await chunks.IndexChunksAsync([Chunk("Members of the assembly are drawn by lot.", 1), Chunk("Dahl, R. (1971). Polyarchy, pp. 12-45.", 2)]);

        Meilisearch.Index index = fixture.Services.GetRequiredService<MeilisearchClient>().Index("chunks");
        async Task<List<ChunkSearchDocument>> FindAsync(string filter)
            => [.. (await index.GetDocumentsAsync<ChunkSearchDocument>(new DocumentsQuery { Filter = $"parentId = \"{parentId}\"{filter}" })).Results];

        await Api.WaitUntilAsync(async () => (await FindAsync("")).Count == 2, "the passages in Meilisearch");
        Assert.StartsWith("Members", Assert.Single(await FindAsync(" AND isReference = false")).ChunkText);

        await chunks.DeleteByParentIdAsync(Guid.Parse(parentId));
    }

    private static Task<LibraryResult> SearchAsync(HttpClient client, string term, Guid tag)
        => client.BrowseLibraryAsync(new
        {
            page = 1,
            pageSize = 20,
            search = term,
            filterOptions = new { typeFilter = new[] { "resource" }, tagFilter = new[] { tag.ToString() } }
        });
}
