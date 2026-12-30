using System.Net.Http.Json;
using System.Text.Json;
using KnowledgeBank.Models;
using KnowledgeBank.IntegrationTests.Infrastructure;
using KnowledgeBank.Models.Chat;
using KnowledgeBank.Services.AI;
using KnowledgeBank.Services.Search;
using Microsoft.Extensions.DependencyInjection;

namespace KnowledgeBank.IntegrationTests;

/// <summary>
/// The combined search behind the chat and the Search page: passages by keyword and by meaning, persons and
/// organisations by keyword. Every search is limited to the test's own items, since the tests share one index.
/// </summary>
[Collection(KennisbankCollection.Name)]
public class ContentSearchTests(KennisbankFixture fixture)
{
    private readonly ChunkSearchIndexService search = fixture.Services.CreateScope().ServiceProvider.GetRequiredService<ChunkSearchIndexService>();

    private static string Keyword(string word) => word + Guid.NewGuid().ToString("N")[..8];

    private static ChunkSearchDocument Chunk(Guid parentId, string text, int part = 1) => new()
    {
        Id = Guid.NewGuid().ToString(), ParentId = parentId.ToString(), ParentType = "resource", ChunkType = "ContentText", ChunkPart = part,
        ChunkText = text, Vectors = new() { ["default"] = FakeAiServer.VectorFor(text) }
    };

    private async Task<List<ChunkSearchResult>> SearchUntilAsync(Func<List<ChunkSearchResult>, bool> ready, string query, float[] embedding, Guid[] onlyIds, string? type = null, int chunksPerParent = 3, bool crop = false)
    {
        List<ChunkSearchResult> results = [];
        await Api.WaitUntilAsync(async () => ready(results = await search.SearchAsync(query, embedding, 15, onlyIds, type, chunksPerParent: chunksPerParent, crop: crop)), $"results for {query}");
        return results;
    }

    [Fact]
    public async Task AResourceWithManyGoodPassages_DoesNotPushOutTheOthers()
    {
        string keyword = Keyword("zonnepark");
        Guid big = Guid.NewGuid();
        Guid[] small = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];
        await search.IndexChunksAsync([
            .. Enumerable.Range(1, 40).Select(i => Chunk(big, $"{keyword} {i}", i)),
            .. small.Select(id => Chunk(id, $"A long passage about many other things that only mentions {keyword} near its very end"))
        ]);

        List<ChunkSearchResult> results = await SearchUntilAsync(r => r.Count == 4, keyword, FakeAiServer.VectorFor($"{keyword} 1"), [big, .. small]);

        Assert.All(results, r => Assert.InRange(r.MatchedChunks.Count, 1, 3));
        Assert.Equal(3, results.Single(r => r.ParentId == big).MatchedChunks.Count);
    }

    [Fact]
    public async Task ReferenceLists_AreLeftOut_UnlessTheirWordsMatch()
    {
        string author = Keyword("Dahl");
        string references = $"{author}, R. (1971). Polyarchy, pp. 12-45.";
        Guid id = Guid.NewGuid();
        await search.IndexChunksAsync([Chunk(id, references, 1), Chunk(id, "Members of the assembly are drawn by lot.", 2)]);

        // As close in meaning as it gets, without a word in common
        List<ChunkSearchResult> byMeaning = await SearchUntilAsync(r => r.Count == 1 && r[0].MatchedChunks.Count > 0, "zzz", FakeAiServer.VectorFor(references), [id]);
        Assert.Equal(["Members of the assembly are drawn by lot."], byMeaning[0].MatchedChunks.Select(c => c.Text));

        List<ChunkSearchResult> byName = await SearchUntilAsync(r => r.Count == 1, author, FakeAiServer.VectorFor("something else"), [id]);
        Assert.Equal(references, byName[0].MatchedChunks[0].Text);
    }

    [Fact]
    public async Task Persons_AreFoundByKeyword_AndByMeaningOnlyWhenAskedFor()
    {
        HttpClient admin = await fixture.LoginAsAdminAsync();
        string name = Keyword("Hobsbawm");
        Guid id = await Api.ReadGuidAsync(await admin.PutAsJsonAsync("/persons", new { name = $"Eric {name}", occupation = "Historian" }));
        float[] vector = FakeAiServer.VectorFor("the person");
        await SearchUntilAsync(r => r.Count == 1, name, vector, [id]);

        LibrarySearchIndexService library = fixture.Services.GetRequiredService<LibrarySearchIndexService>();
        await library.UpdateEntityVectorAsync(id, vector);

        List<ChunkSearchResult> typed = await SearchUntilAsync(r => r.Count == 1, "zzz", vector, [id], "person");
        Assert.Equal("Historian", Assert.Single(typed[0].MatchedChunks).Text);
        Assert.Empty(await search.SearchAsync("zzz", vector, 15, [id]));
        Assert.Empty(await search.SearchAsync(name, vector, 15, [id], "organisation"));
        Assert.Empty(await search.SearchAsync(name, vector, 15, [id], "resource"));

        // The search page gets the match marked
        List<ChunkSearchResult> cropped = await search.SearchAsync("historian", vector, 15, [id], crop: true);
        Assert.Equal("\u0001Historian\u0002", Assert.Single(cropped[0].MatchedChunks).Text);
    }

    [Fact]
    public async Task ExcludedItems_StayOut()
    {
        string keyword = Keyword("waterschap");
        Guid[] ids = [Guid.NewGuid(), Guid.NewGuid()];
        await search.IndexChunksAsync(ids.Select(id => Chunk(id, $"About the {keyword}")));
        float[] vector = FakeAiServer.VectorFor(keyword);
        await SearchUntilAsync(r => r.Count == 2, keyword, vector, ids);

        Assert.Equal([ids[1]], (await search.SearchAsync(keyword, vector, 15, ids, excludeIds: [ids[0]])).Select(r => r.ParentId));
    }

    [Fact]
    public async Task OnlyPersonsWithAProfile_CountAsProfileMatches()
    {
        HttpClient admin = await fixture.LoginAsAdminAsync();
        string topic = Keyword("kernfusie");
        Guid nameOnly = await Api.ReadGuidAsync(await admin.PutAsJsonAsync("/persons", new { name = $"Jan {topic}" }));
        Guid expert = await Api.ReadGuidAsync(await admin.PutAsJsonAsync("/persons", new { name = "Piet", occupation = $"Professor of {topic}" }));
        LibrarySearchIndexService library = fixture.Services.GetRequiredService<LibrarySearchIndexService>();
        await SearchUntilAsync(r => r.Count == 2, topic, FakeAiServer.VectorFor(topic), [nameOnly, expert]);

        var profiles = await library.SearchPersonProfilesAsync(topic, FakeAiServer.VectorFor(topic), 10, [nameOnly, expert]);

        Assert.Equal([expert], profiles.Select(p => p.Id));
    }

    [Fact]
    public async Task AWeakProfileMatch_DoesNotMakeSomeoneAnExpert()
    {
        HttpClient admin = await fixture.LoginAsAdminAsync();
        Guid person = await Api.ReadGuidAsync(await admin.PutAsJsonAsync("/persons", new { name = Keyword("Piet"), occupation = "Alderman" }));
        LibrarySearchIndexService library = fixture.Services.GetRequiredService<LibrarySearchIndexService>();
        float[] meaning = FakeAiServer.VectorFor($"mayors {person}");
        await Api.WaitUntilAsync(async () => (await library.SearchPersonProfilesAsync("alderman", meaning, 10, [person])).Count == 1, "the person in Meilisearch");

        Assert.Empty(await library.SearchPersonProfilesAsync("zxqvw", meaning, 10, [person]));

        await library.UpdateEntityVectorAsync(person, meaning);
        await Api.WaitUntilAsync(async () => (await library.SearchPersonProfilesAsync("zxqvw", meaning, 10, [person])).Count == 1, "the person to match by meaning");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("person")]
    public async Task OnTheLibraryPage_PersonsAreFoundByMeaning_OnlyWithAnOccupation(string? type)
    {
        HttpClient admin = await fixture.LoginAsAdminAsync();
        string name = Keyword("Braudel");
        Guid nameOnly = await Api.ReadGuidAsync(await admin.PutAsJsonAsync("/persons", new { name = $"Fernand {name}" }));
        Guid historian = await Api.ReadGuidAsync(await admin.PutAsJsonAsync("/persons", new { name = $"Paule {name}", occupation = "Historian" }));
        LibrarySearchIndexService library = fixture.Services.GetRequiredService<LibrarySearchIndexService>();
        LibraryFilterOptions? options = type == null ? null : new() { TypeFilter = [type] };
        float[] vector = FakeAiServer.VectorFor(name);

        async Task<Guid[]> FindAsync(string query) => (await library.SearchAsync(query, options, 1, 20, vector)).Ids;

        await Api.WaitUntilAsync(async () => (await FindAsync(name)).Length == 2, "both persons to be found by name");
        await library.UpdateEntityVectorAsync(nameOnly, vector);
        await library.UpdateEntityVectorAsync(historian, vector);
        await Api.WaitUntilAsync(async () => (await FindAsync("zxqvw")).Length > 0, "a person to be found by meaning");

        Assert.Equal([historian], await FindAsync("zxqvw"));
    }

    [Fact]
    public async Task AnotherSpellingOfAName_IsFoundByItsRarestWord()
    {
        HttpClient admin = await fixture.LoginAsAdminAsync();
        string first = Keyword("Chris"), last = Keyword("Bacon");
        Guid id = await Api.ReadGuidAsync(await admin.PutAsJsonAsync("/persons", new { name = $"{first} Peterson {last}" }));
        foreach (string other in new[] { "Jansen", "Smit", "Visser" })
            await admin.PutAsJsonAsync("/persons", new { name = $"{first} {other}" });

        LibrarySearchIndexService library = fixture.Services.GetRequiredService<LibrarySearchIndexService>();
        LibraryFilterOptions persons = new() { TypeFilter = ["person"] };
        await Api.WaitUntilAsync(async () => (await library.SearchWithScoresAsync(first, persons, 10)).Count == 4, "the persons in Meilisearch");

        Assert.Equal([id], (await library.SearchWithScoresAsync($"{first} P. {last}", persons, 10)).Select(p => p.Id));
    }

    [Fact]
    public async Task SearchingInsideAPerson_PointsToItsDetails()
    {
        HttpClient admin = await fixture.LoginAsAdminAsync();
        Guid id = await admin.CreatePersonAsync();

        using IServiceScope scope = fixture.Services.CreateScope();
        string result = await scope.ServiceProvider.GetRequiredService<ChatToolExecutor>().ExecuteAsync(
            new MistralToolCall("call-1", "search_item_content", JsonSerializer.Serialize(new { id, query = "anything" })), "Test question",
            new ChatToolContext(Guid.NewGuid(), Guid.NewGuid().ToString(), IsOwner: false, null, "test-connection", IncludeLibrary: true), CancellationToken.None);

        Assert.StartsWith("Error: this is a person, which has no text to search. Use get_item_details", result);
    }
}
