using KnowledgeBank.Models;
using KnowledgeBank.Models.Chat;
using KnowledgeBank.Services.AI;

namespace KnowledgeBank.Tests.AI;

/// <summary>
/// With library search off, a project chat offers library matches outside the project: any relevant one when the project
/// had nothing relevant, otherwise only ones about as relevant as the project's best hit
/// </summary>
public class LibraryHintTests
{
    private static LibraryItemWithChunks Hit(string name, float score, string type = "resource") => new()
    {
        Item = new LibraryItem { Id = Guid.NewGuid(), Name = name, Type = type },
        MatchedChunks = [],
        Score = score
    };

    private static string[] Offered(LibraryItemWithChunks[] elsewhere, float? projectBest)
        => [.. ChatToolExecutor.PickLibraryHints(elsewhere, projectBest).Select(h => h.Name)];

    [Fact]
    public void WithoutProjectHits_EveryRelevantLibraryMatchIsOffered()
        => Assert.Equal(["Relevant", "Weaker but relevant"], Offered([Hit("Relevant", 0.8f), Hit("Weaker but relevant", 0.4f), Hit("Irrelevant", 0.1f)], projectBest: null));

    [Fact]
    public void WithProjectHits_OnlyMatchesAboutAsRelevantAreOffered()
        => Assert.Equal(["Better", "Slightly worse"], Offered([Hit("Better", 0.85f), Hit("Slightly worse", 0.76f), Hit("Clearly worse", 0.7f)], projectBest: 0.8f));

    [Fact]
    public void AWeakProjectHit_DoesNotLowerTheBarBelowTheRelevanceThreshold()
        => Assert.Equal(["Above"], Offered([Hit("Above", 0.26f), Hit("Below", 0.24f)], projectBest: 0.27f));

    [Fact]
    public void NoLibraryMatches_OffersNothing()
    {
        Assert.Empty(Offered([], projectBest: null));
        Assert.Empty(Offered([], projectBest: 0.8f));
    }

    [Fact]
    public void AnOfferedItem_KeepsItsIdNameAndType()
    {
        LibraryItemWithChunks person = Hit("Jane Doe", 0.9f, type: "person");

        LibraryHintItem offered = Assert.Single(ChatToolExecutor.PickLibraryHints([person], projectBest: null));

        Assert.Equal(new LibraryHintItem(person.Item.Id, "Jane Doe", "person"), offered);
    }
}
