using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using KnowledgeBank.IntegrationTests.Infrastructure;
using KnowledgeBank.Models.Chat;
using KnowledgeBank.Services.AI;
using Microsoft.Extensions.DependencyInjection;

namespace KnowledgeBank.IntegrationTests;

/// <summary>
/// find_experts searches resources on a topic and lists the people linked to them in three sections: persons who wrote
/// or helped produce them, organisations with the people the library links to them, and persons who are only what the
/// resources are about. The test library shares one database and its fake embeddings give every text some similarity,
/// so the scenarios run in a project with library search off, where only the test's own resources count.
/// </summary>
[Collection(KennisbankCollection.Name)]
public class ChatFindExpertsTests(KennisbankFixture fixture)
{
    /// <summary>
    /// In the project: a 2025 study by Ann and the institute, a 2010 study by Bob that Ann helped produce, a 2024
    /// interview about Carl that the institute produced, a report by Dan (trashed), and Eve, whose profile is about the
    /// topic. Outside it: a study by Frank. Ann works at the institute as a researcher.
    /// </summary>
    private record Setup(Guid RootId, string Topic, string Ann, string Bob, string Carl, string Dan, string Eve, string Frank, string Institute,
        Guid FranksStudy);

    private async Task<Setup> CreateSetupAsync()
    {
        var (creator, _) = await fixture.LoginAsNewUserAsync();
        HttpClient admin = await fixture.LoginAsAdminAsync();
        Guid typeId = await admin.CreateResourceTypeAsync();

        // The topic is in the resource titles and Eve's profile; the names carry a marker of their own, so no one
        // matches the topic by name
        string topic = "warmtenet" + Guid.NewGuid().ToString("N")[..8];
        string names = Guid.NewGuid().ToString("N")[..6];
        Setup s = new(await creator.CreateProjectAsync(), topic, $"Ann {names}", $"Bob {names}", $"Carl {names}", $"Dan {names}", $"Eve {names}",
            $"Frank {names}", $"Institute {names}", Guid.Empty);

        Guid ann = await CreatePersonAsync(admin, s.Ann, occupation: "Researcher");
        Guid bob = await CreatePersonAsync(admin, s.Bob);
        Guid carl = await CreatePersonAsync(admin, s.Carl);
        Guid dan = await CreatePersonAsync(admin, s.Dan);
        Guid eve = await CreatePersonAsync(admin, s.Eve, description: $"Has worked on {topic} for twenty years");
        Guid frank = await CreatePersonAsync(admin, s.Frank);
        Guid institute = await Api.ReadGuidAsync(await admin.PutAsJsonAsync("/organisations", new { name = s.Institute }));
        await Api.EnsureAsync(await admin.PostAsync($"/organisations/{institute}/related-persons/{ann}?role=researcher", null), HttpStatusCode.NoContent);

        Guid newStudy = await CreateResourceAsync(admin, typeId, $"New study on {topic}", new DateTime(2025, 3, 1, 0, 0, 0, DateTimeKind.Utc), (ann, "person"), (institute, "organisation"));
        Guid oldStudy = await CreateResourceAsync(admin, typeId, $"Old study on {topic}", new DateTime(2010, 6, 1, 0, 0, 0, DateTimeKind.Utc), (bob, "person"));
        Guid interview = await CreateResourceAsync(admin, typeId, $"Interview on {topic}", new DateTime(2024, 9, 1, 0, 0, 0, DateTimeKind.Utc));
        Guid report = await CreateResourceAsync(admin, typeId, $"Report on {topic}", null, (dan, "person"));
        Guid franksStudy = await CreateResourceAsync(admin, typeId, $"Other study on {topic}", null, (frank, "person"));

        await Api.EnsureAsync(await admin.PostAsync($"/persons/{ann}/related-resources/{oldStudy}?role=production", null), HttpStatusCode.NoContent);
        await Api.EnsureAsync(await admin.PostAsync($"/persons/{carl}/related-resources/{interview}?role=subject", null), HttpStatusCode.NoContent);
        await Api.EnsureAsync(await admin.PostAsync($"/organisations/{institute}/related-resources/{interview}?role=production", null), HttpStatusCode.NoContent);
        await Api.EnsureAsync(await admin.PatchAsync($"/persons/{dan}/trash", null), HttpStatusCode.NoContent);

        foreach (Guid id in new[] { newStudy, oldStudy, interview, report, eve })
            await Api.EnsureAsync(await creator.PostAsync($"/projects/{s.RootId}/items/{id}", null), HttpStatusCode.NoContent);
        foreach (Guid id in new[] { newStudy, oldStudy, interview, report, franksStudy })
            await fixture.WaitForEmbeddingAsync(id);

        return s with { FranksStudy = franksStudy };
    }

    [Fact]
    public async Task AuthorsAndContributors_AreListedWithTheirProfile_ReasonsAndTopWork()
    {
        Setup s = await CreateSetupAsync();

        string result = await FindAsync(s.RootId, includeLibrary: false, s.Topic, s.Ann, s.Bob, s.Eve);

        Assert.StartsWith($"Experts on \"{s.Topic}\", from 4 relevant resources in this project.", result);
        string persons = Section(result, "PERSONS:");

        Assert.Contains($"{s.Ann} (Researcher; {s.Institute}) [SRC:", persons);
        Assert.Contains("   Why: 2 relevant resources (most recent 2025) · ", Block(persons, s.Ann));
        Assert.Contains("author of 1", Block(persons, s.Ann));
        Assert.Contains("contributed to 1", Block(persons, s.Ann));
        Assert.Contains($"   - New study on {s.Topic} (2025) [SRC:", Block(persons, s.Ann));
        Assert.Contains($"   - Old study on {s.Topic} (2010) [SRC:", Block(persons, s.Ann));

        Assert.Contains("   Why: 1 relevant resource (most recent 2010) · author of 1", Block(persons, s.Bob));
        Assert.Contains("   Why: profile matches the topic", Block(persons, s.Eve));
    }

    [Fact]
    public async Task OrganisationsComeSeparately_WithThePeopleTheLibraryLinksToThem()
    {
        Setup s = await CreateSetupAsync();

        string result = await FindAsync(s.RootId, includeLibrary: false, s.Topic, s.Institute);
        string organisations = Block(Section(result, "ORGANISATIONS (a starting point for contact):"), s.Institute);

        Assert.Contains("   Why: 2 relevant resources (most recent 2025) · ", organisations);
        Assert.Contains("author of 1", organisations);
        Assert.Contains("contributed to 1", organisations);
        Assert.Contains($"   People the library links to it: {s.Ann} (researcher) [SRC:", organisations);
        // Under PERSONS it only shows as Ann's affiliation, never as an entry of its own
        Assert.DoesNotMatch($@"(?m)^\d+\. {s.Institute}", Section(result, "PERSONS:"));
    }

    [Fact]
    public async Task PersonsTheResourcesAreOnlyAbout_ComeLast_WithAHintToCheckTheText()
    {
        Setup s = await CreateSetupAsync();

        string result = await FindAsync(s.RootId, includeLibrary: false, s.Topic, s.Carl);
        string subjects = Section(result, "ONLY THE SUBJECT OF RELEVANT RESOURCES");

        Assert.Contains("check with search_item_content on that resource and their name", subjects);
        Assert.Contains($"- {s.Carl} [SRC:", subjects);
        Assert.Contains($"]: subject of Interview on {s.Topic} (2024) [SRC:", subjects);
        Assert.DoesNotMatch($@"(?m)^\d+\. {s.Carl}", Section(result, "PERSONS:"));
    }

    [Fact]
    public async Task TrashedPersons_AndResourcesOutsideTheProject_AreLeftOutWithLibraryOff()
    {
        Setup s = await CreateSetupAsync();

        string result = await FindAsync(s.RootId, includeLibrary: false, s.Topic, s.Ann);

        Assert.DoesNotContain(s.Dan, result);
        Assert.DoesNotContain(s.Frank, result);
        Assert.DoesNotContain("not in this project", result);
    }

    [Fact]
    public async Task WithLibraryOn_WorkOutsideTheProjectCounts_AndIsMarked()
    {
        Setup s = await CreateSetupAsync();

        string result = await FindAsync(s.RootId, includeLibrary: true, s.Topic, s.Frank, $"Other study on {s.Topic}");

        Assert.Contains("in this project and the rest of the library.", result);
        Assert.Contains($"   - Other study on {s.Topic} (undated) (not in this project) [SRC:{s.FranksStudy}]", Block(Section(result, "PERSONS:"), s.Frank));
        Assert.DoesNotContain(s.Dan, result);
    }

    [Fact]
    public async Task AnEmptyProject_NeverFallsBackToTheWholeLibrary()
    {
        var (creator, _) = await fixture.LoginAsNewUserAsync();
        Guid emptyRootId = await creator.CreateProjectAsync();

        Assert.Equal("This project has no library items yet.", await RunAsync(emptyRootId, false, JsonSerializer.Serialize(new { topic = "anything" })));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"topic":"   "}""")]
    public async Task AMissingTopic_IsAnError(string arguments)
        => Assert.Equal("Error: missing topic", await RunAsync(null, false, arguments));

    /// <summary>
    /// Runs find_experts until every expected text shows, and with library search off until all four project resources
    /// count, since Meilisearch and the person embeddings catch up asynchronously
    /// </summary>
    private async Task<string> FindAsync(Guid rootId, bool includeLibrary, string topic, params string[] expected)
    {
        string result = "";
        await Api.WaitUntilAsync(async () =>
        {
            result = await RunAsync(rootId, includeLibrary, JsonSerializer.Serialize(new { topic }));
            return expected.All(result.Contains) && (includeLibrary || result.Contains("from 4 relevant resources in this project."));
        }, $"{string.Join(", ", expected)} to be found");

        return result;
    }

    private async Task<string> RunAsync(Guid? rootId, bool includeLibrary, string arguments)
    {
        using IServiceScope scope = fixture.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ChatToolExecutor>().ExecuteAsync(
            new MistralToolCall("call-1", "find_experts", arguments),
            "Test question",
            new ChatToolContext(Guid.NewGuid(), Guid.NewGuid().ToString(), IsOwner: false, rootId, "test-connection", includeLibrary),
            CancellationToken.None);
    }

    /// <summary>The part of the result under a section heading, up to the next one</summary>
    private static string Section(string result, string heading)
    {
        int start = result.IndexOf(heading, StringComparison.Ordinal);
        if (start < 0) return "";

        int end = result.IndexOf("\n\n", start, StringComparison.Ordinal);
        return end < 0 ? result[start..] : result[start..end];
    }

    /// <summary>One entry of a section: its first line with the name and the indented lines under it</summary>
    private static string Block(string section, string name)
    {
        string[] lines = section.Split('\n');
        int first = Array.FindIndex(lines, l => l.Contains(name) && !l.StartsWith("   "));
        Assert.True(first >= 0, $"{name} isn't listed in:\n{section}");

        return string.Join('\n', lines.Skip(first).TakeWhile((l, i) => i == 0 || l.StartsWith("   ")));
    }

    private static async Task<Guid> CreatePersonAsync(HttpClient admin, string name, string? occupation = null, string? description = null)
        => await Api.ReadGuidAsync(await admin.PutAsJsonAsync("/persons", new { name, occupation, description }));

    private static async Task<Guid> CreateResourceAsync(HttpClient admin, Guid typeId, string title, DateTime? published, params (Guid Id, string Type)[] authors)
        => await Api.ReadGuidAsync(await admin.PutAsJsonAsync("/resources", new
        {
            title,
            typeId = typeId.ToString(),
            languageCode = "en",
            publicationDate = published,
            authors = authors.Select(a => new { value = a.Id.ToString(), type = a.Type }).ToArray()
        }));
}
