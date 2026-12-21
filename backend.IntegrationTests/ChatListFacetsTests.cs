using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using KnowledgeBank.IntegrationTests.Infrastructure;
using KnowledgeBank.Models;
using KnowledgeBank.Models.Chat;
using KnowledgeBank.Services.AI;
using Microsoft.Extensions.DependencyInjection;

namespace KnowledgeBank.IntegrationTests;

/// <summary>
/// list_facets tells the model which regions, journals and resource types exist and how many active resources have
/// each, within the same scope as the other tools: the whole library, a project with library search off, or a
/// project with it on (both counts). The tests share one database, so every name carries a marker of its own and
/// only that test's values are checked.
/// </summary>
[Collection(KennisbankCollection.Name)]
public class ChatListFacetsTests(KennisbankFixture fixture)
{
    /// <summary>
    /// A project with three resources, one of them trashed, and one resource outside it:
    /// Alpha is on both active project resources, the trashed one and the outside one; Beta on one project resource;
    /// Gamma only outside; Delta on nothing
    /// </summary>
    private record Setup(Guid RootId, string Marker, string Alpha, string Beta, string Gamma, string Delta);

    private async Task<Setup> CreateSetupAsync()
    {
        var (creator, _) = await fixture.LoginAsNewUserAsync();
        HttpClient admin = await fixture.LoginAsAdminAsync();
        Guid typeId = await admin.CreateResourceTypeAsync();
        string marker = NewMarker();

        Guid rootId = await creator.CreateProjectAsync();
        Guid first = await admin.CreateResourceAsync(typeId);
        Guid second = await admin.CreateResourceAsync(typeId);
        Guid trashed = await admin.CreateResourceAsync(typeId);
        Guid outside = await admin.CreateResourceAsync(typeId);
        foreach (Guid id in new[] { first, second, trashed })
            await Api.EnsureAsync(await creator.PostAsync($"/projects/{rootId}/items/{id}", null), HttpStatusCode.NoContent);

        Setup s = new(rootId, marker, $"Alpha {marker}", $"Beta {marker}", $"Gamma {marker}", $"Delta {marker}");
        Guid alpha = await CreateRegionAsync(admin, s.Alpha);
        Guid beta = await CreateRegionAsync(admin, s.Beta);
        Guid gamma = await CreateRegionAsync(admin, s.Gamma);
        await CreateRegionAsync(admin, s.Delta);

        foreach (Guid id in new[] { first, second, trashed, outside })
            await AddRegionAsync(admin, id, alpha);
        await AddRegionAsync(admin, first, beta);
        await AddRegionAsync(admin, outside, gamma);
        await Api.EnsureAsync(await admin.PatchAsync($"/resources/{trashed}/trash", null), HttpStatusCode.NoContent);

        return s;
    }

    [Fact]
    public async Task InAProjectWithLibraryOff_OnlyItsActiveResourcesCount_MostUsedFirst()
    {
        Setup s = await CreateSetupAsync();

        string result = await ListAsync(s.RootId, includeLibrary: false, new { facet = "region" });

        Assert.StartsWith("Regions in this project, most-used first:", result);
        Assert.Contains($"- {s.Alpha}: 2 resources\n- {s.Beta}: 1 resource\n", result);
        Assert.DoesNotContain(s.Gamma, result);
        Assert.DoesNotContain(s.Delta, result);
        Assert.EndsWith("Use these exact names in browse_library.", result);
    }

    [Fact]
    public async Task InAProjectWithLibraryOn_BothCountsAreGiven()
    {
        Setup s = await CreateSetupAsync();

        string result = await ListMatchingAsync(s.RootId, includeLibrary: true, "region", s.Marker, s.Delta);

        Assert.Contains("with their number of resources in this project and in the whole library", result);
        Assert.Contains($"- {s.Alpha}: 2 in this project, 3 in the whole library", result);
        Assert.Contains($"- {s.Beta}: 1 in this project, 1 in the whole library", result);
        Assert.Contains($"- {s.Gamma}: 0 in this project, 1 in the whole library", result);
    }

    [Fact]
    public async Task AQuery_FindsValuesByName_AlsoThoseNoResourceHasYet()
    {
        Setup s = await CreateSetupAsync();

        string result = await ListMatchingAsync(null, includeLibrary: false, "region", s.Marker, s.Delta);

        Assert.Contains($"whose name matches \"{s.Marker}\" (approximate matching), with their number of resources in the library:", result);
        Assert.Contains($"- {s.Alpha}: 3 resources", result);
        Assert.Contains($"- {s.Gamma}: 1 resource", result);
        Assert.Contains($"- {s.Delta}: 0 resources", result);
    }

    [Fact]
    public async Task JournalsAndResourceTypes_AreCountedFromTheResources()
    {
        HttpClient admin = await fixture.LoginAsAdminAsync();
        string marker = NewMarker();
        Guid typeId = await Api.ReadGuidAsync(await admin.PutAsJsonAsync("/resource-types", new { name = $"Kind {marker}" }));
        Guid journalId = await Api.ReadGuidAsync(await admin.PutAsJsonAsync("/journals", new { name = $"Journal {marker}" }));

        await CreateResourceInJournalAsync(admin, typeId, journalId);
        await CreateResourceInJournalAsync(admin, typeId, journalId);
        await admin.CreateResourceAsync(typeId);

        Assert.Contains($"- Kind {marker}: 3 resources", await ListMatchingAsync(null, false, "resourceType", marker, $"Kind {marker}"));
        Assert.Contains($"- Journal {marker}: 2 resources", await ListMatchingAsync(null, false, "journal", marker, $"Journal {marker}"));
    }

    [Fact]
    public async Task AtMost30ValuesAreListed_AndItSaysHowManyThereAre()
    {
        HttpClient admin = await fixture.LoginAsAdminAsync();
        string marker = NewMarker();
        for (int i = 1; i <= 35; i++)
            await CreateRegionAsync(admin, $"Place {i:D2} {marker}");

        string result = "";
        await Api.WaitUntilAsync(async () =>
        {
            result = await ListAsync(null, false, new { facet = "region", query = marker });
            return result.Contains("(30 of 35 shown)");
        }, "all 35 regions to become searchable");

        Assert.Equal(30, result.Split('\n').Count(line => line.StartsWith("- Place ")));
    }

    [Fact]
    public async Task NothingToList_SaysSo()
    {
        var (creator, _) = await fixture.LoginAsNewUserAsync();
        Guid emptyRootId = await creator.CreateProjectAsync();

        Assert.Equal("No resources in this project have a journal yet.", await ListAsync(emptyRootId, false, new { facet = "journal" }));
        string unknown = NewMarker();
        Assert.Equal($"No regions match \"{unknown}\".", await ListAsync(null, false, new { facet = "region", query = unknown }));
    }

    [Theory]
    [InlineData("""{"facet":"tag"}""")]
    [InlineData("""{"query":"nether"}""")]
    public async Task AnUnknownFacet_IsAnError(string arguments)
        => Assert.Equal("Error: facet must be \"region\", \"journal\" or \"resourceType\"", await RunAsync(null, false, arguments));

    /// <summary>Lists by name, waiting until Meilisearch has indexed the last value created</summary>
    private async Task<string> ListMatchingAsync(Guid? rootId, bool includeLibrary, string facet, string query, string lastCreated)
    {
        string result = "";
        await Api.WaitUntilAsync(async () =>
        {
            result = await ListAsync(rootId, includeLibrary, new { facet, query });
            return result.Contains(lastCreated);
        }, $"{lastCreated} to become searchable");

        return result;
    }

    private Task<string> ListAsync(Guid? rootId, bool includeLibrary, object args)
        => RunAsync(rootId, includeLibrary, JsonSerializer.Serialize(args));

    private async Task<string> RunAsync(Guid? rootId, bool includeLibrary, string arguments)
    {
        using IServiceScope scope = fixture.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ChatToolExecutor>().ExecuteAsync(
            new MistralToolCall("call-1", "list_facets", arguments),
            "Test question",
            new ChatToolContext(Guid.NewGuid(), Guid.NewGuid().ToString(), IsOwner: false, rootId, "test-connection", includeLibrary),
            CancellationToken.None);
    }

    private static async Task<Guid> CreateRegionAsync(HttpClient admin, string name)
        => await Api.ReadGuidAsync(await admin.PutAsJsonAsync("/regions", new { name }));

    private static async Task AddRegionAsync(HttpClient admin, Guid resourceId, Guid regionId)
        => await Api.EnsureAsync(await admin.PostAsync($"/resources/{resourceId}/regions/{regionId}", null), HttpStatusCode.NoContent);

    private static async Task CreateResourceInJournalAsync(HttpClient admin, Guid typeId, Guid journalId)
        => await Api.ReadGuidAsync(await admin.PutAsJsonAsync("/resources", new
        {
            title = Api.Unique("Article"),
            typeId = typeId.ToString(),
            journalId = journalId.ToString(),
            languageCode = "en"
        }));

    private static string NewMarker() => "facet" + Guid.NewGuid().ToString("N")[..10];
}
