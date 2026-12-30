using KnowledgeBank.IntegrationTests.Infrastructure;
using Meilisearch;
using Microsoft.Extensions.DependencyInjection;

namespace KnowledgeBank.IntegrationTests;

/// <summary>
/// Scores by meaning lie close together, so without the distribution they always beat scores by keyword in long searches,
/// and no limit on the score can tell a relevant passage from an irrelevant one
/// </summary>
[Collection(KennisbankCollection.Name)]
public class PassageDistributionTests(KennisbankFixture fixture)
{
    [Theory]
    [InlineData("chunks")]
    [InlineData("attachment-chunks")]
    [InlineData("project-doc-chunks")]
    [InlineData("entities")]
    public async Task EveryIndexWithPassagesOrPersons_SpreadsItsScoresByMeaning(string index)
    {
        MeilisearchClient client = fixture.Services.GetRequiredService<MeilisearchClient>();

        Embedder embedder = (await client.Index(index).GetEmbeddersAsync())["default"];

        Assert.Equal(1024, embedder.Dimensions);
        Assert.Equal(0.78, embedder.Distribution!.Mean, precision: 4);
        Assert.Equal(0.08, embedder.Distribution.Sigma, precision: 4);
    }
}
