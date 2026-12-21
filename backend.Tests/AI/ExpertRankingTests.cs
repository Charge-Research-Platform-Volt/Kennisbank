using KnowledgeBank.Models;
using KnowledgeBank.Services.AI;

namespace KnowledgeBank.Tests.AI;

/// <summary>
/// find_experts ranks people by the relevance of their linked resources times how recent those are, plus a profile
/// match, and explains each rank from the same data
/// </summary>
public class ExpertRankingTests
{
    private static readonly DateTime Now = new(2026, 12, 21, 0, 0, 0, DateTimeKind.Utc);

    private static DateTime YearsAgo(double years) => Now.AddDays(-years * 365.25);
    private static ExpertRanking.Hit Hit(float relevance, DateTime? published = null, string title = "Resource")
        => new(Guid.NewGuid(), title, relevance, published);
    private static ResourceLink Link(ExpertRanking.Hit hit, Guid itemId, string name, LinkKind kind = LinkKind.Author, string? role = null)
        => new(hit.ResourceId, itemId, name, "person", kind, role);

    [Theory]
    [InlineData(0, 1)]
    [InlineData(2.5, 0.7071)]
    [InlineData(5, 0.5)]
    [InlineData(20, 0.5)]
    [InlineData(-1, 1)]
    public void Recency_HalvesEveryFiveYears_ButNeverDropsBelowTheFloor(double yearsAgo, double expected)
        => Assert.Equal(expected, ExpertRanking.Recency(YearsAgo(yearsAgo), Now), precision: 3);

    [Fact]
    public void Recency_OfUndatedWork_IsNeutral()
        => Assert.Equal(ExpertRanking.UndatedRecency, ExpertRanking.Recency(null, Now));

    [Fact]
    public void TheScore_IsTheSumOfRelevanceTimesRecency()
    {
        ExpertRanking.Hit recent = Hit(0.8f, Now);
        ExpertRanking.Hit old = Hit(0.6f, YearsAgo(10));
        Guid person = Guid.NewGuid();

        ExpertRanking.Candidate candidate = Assert.Single(ExpertRanking.Rank([recent, old], [Link(recent, person, "Ann"), Link(old, person, "Ann")], Now));

        Assert.Equal(0.8 * 1 + 0.6 * 0.5, candidate.Score, precision: 4);
    }

    [Fact]
    public void RecentWork_OutranksEquallyRelevantOldWork()
    {
        ExpertRanking.Hit recent = Hit(0.7f, YearsAgo(1));
        ExpertRanking.Hit old = Hit(0.7f, YearsAgo(12));

        List<ExpertRanking.Candidate> ranked = ExpertRanking.Rank([recent, old], [Link(old, Guid.NewGuid(), "Old"), Link(recent, Guid.NewGuid(), "Recent")], Now);

        Assert.Equal(["Recent", "Old"], ranked.Select(c => c.Name));
    }

    [Fact]
    public void AResourceLinkedTwice_CountsOnce()
    {
        ExpertRanking.Hit hit = Hit(0.8f, Now);
        Guid person = Guid.NewGuid();

        ExpertRanking.Candidate candidate = Assert.Single(ExpertRanking.Rank([hit],
            [Link(hit, person, "Ann"), Link(hit, person, "Ann", LinkKind.Production, "production")], Now));

        Assert.Equal(0.8, candidate.Score, precision: 4);
        Assert.Equal(2, candidate.Work.Count);
    }

    [Fact]
    public void LinksToResourcesThatWerentFound_AreIgnored()
    {
        ExpertRanking.Hit found = Hit(0.8f);
        ExpertRanking.Hit notFound = Hit(0.9f);

        List<ExpertRanking.Candidate> ranked = ExpertRanking.Rank([found], [Link(notFound, Guid.NewGuid(), "Elsewhere")], Now);

        Assert.Empty(ranked);
    }

    [Fact]
    public void AProfileMatch_AddsToTheScore_AndCanStandOnItsOwn()
    {
        ExpertRanking.Hit hit = Hit(0.5f, Now);
        Guid linked = Guid.NewGuid();
        Guid profileOnly = Guid.NewGuid();
        Dictionary<Guid, (string Name, float Score)> profiles = new()
        {
            [linked] = ("Ann", 0.4f),
            [profileOnly] = ("Bob", 0.6f)
        };

        List<ExpertRanking.Candidate> ranked = ExpertRanking.Rank([hit], [Link(hit, linked, "Ann")], Now, profiles);

        Assert.Equal(["Ann", "Bob"], ranked.Select(c => c.Name));
        Assert.Equal(0.9, ranked[0].Score, precision: 4);
        Assert.Equal(0.4f, ranked[0].ProfileMatch);

        ExpertRanking.Candidate bob = ranked[1];
        Assert.Equal("person", bob.Type);
        Assert.Empty(bob.Work);
        Assert.Equal(0.6, bob.Score, precision: 4);
    }

    [Fact]
    public void EqualScores_AreOrderedByName()
    {
        ExpertRanking.Hit hit = Hit(0.5f, Now);

        List<ExpertRanking.Candidate> ranked = ExpertRanking.Rank([hit],
            [Link(hit, Guid.NewGuid(), "charlie"), Link(hit, Guid.NewGuid(), "Bob"), Link(hit, Guid.NewGuid(), "alice")], Now);

        Assert.Equal(["alice", "Bob", "charlie"], ranked.Select(c => c.Name));
    }

    [Fact]
    public void Reasons_CountTheResources_TheirLatestYear_TheRolesMostFirst_AndTheProfileMatch()
    {
        ExpertRanking.Hit a = Hit(0.8f, new DateTime(2025, 3, 1));
        ExpertRanking.Hit b = Hit(0.7f, new DateTime(2021, 6, 1));
        ExpertRanking.Hit c = Hit(0.6f);
        Guid person = Guid.NewGuid();

        ExpertRanking.Candidate candidate = Assert.Single(ExpertRanking.Rank([a, b, c],
            [Link(c, person, "Ann", LinkKind.Production, "production"), Link(a, person, "Ann"), Link(b, person, "Ann")],
            Now, new Dictionary<Guid, (string, float)> { [person] = ("Ann", 0.5f) }));

        Assert.Equal("3 relevant resources (most recent 2025) · author of 2, contributed to 1 · profile matches the topic", ExpertRanking.Reasons(candidate));
    }

    [Theory]
    [InlineData(LinkKind.Production, "editor", "editor of 1")]
    [InlineData(LinkKind.Production, null, "contributed to 1")]
    [InlineData(LinkKind.Production, "Production", "contributed to 1")]
    [InlineData(LinkKind.Subject, "subject", "subject of 1")]
    public void Reasons_NameTheRole(LinkKind kind, string? role, string expected)
    {
        ExpertRanking.Hit hit = Hit(0.5f);

        ExpertRanking.Candidate candidate = Assert.Single(ExpertRanking.Rank([hit], [Link(hit, Guid.NewGuid(), "Ann", kind, role)], Now));

        Assert.Equal($"1 relevant resource (undated) · {expected}", ExpertRanking.Reasons(candidate));
    }

    [Fact]
    public void Reasons_ForAProfileMatchAlone_SayOnlyThat()
    {
        ExpertRanking.Candidate candidate = Assert.Single(ExpertRanking.Rank([], [], Now,
            new Dictionary<Guid, (string, float)> { [Guid.NewGuid()] = ("Ann", 0.5f) }));

        Assert.Equal("profile matches the topic", ExpertRanking.Reasons(candidate));
    }

    [Fact]
    public void TopWork_IsTheMostRelevantAndRecent_EachResourceOnce()
    {
        ExpertRanking.Hit strongOld = Hit(0.9f, YearsAgo(20), "Strong but old");
        ExpertRanking.Hit recent = Hit(0.6f, Now, "Recent");
        ExpertRanking.Hit weak = Hit(0.3f, Now, "Weak");
        ExpertRanking.Hit weakest = Hit(0.1f, Now, "Weakest");
        Guid person = Guid.NewGuid();

        ExpertRanking.Candidate candidate = Assert.Single(ExpertRanking.Rank([strongOld, recent, weak, weakest],
            [Link(strongOld, person, "Ann"), Link(recent, person, "Ann"), Link(recent, person, "Ann", LinkKind.Production), Link(weak, person, "Ann"), Link(weakest, person, "Ann")], Now));

        // 0.6 × 1 beats 0.9 × 0.5
        Assert.Equal(["Recent", "Strong but old", "Weak"], ExpertRanking.TopWork(candidate, 3, Now).Select(h => h.Title));
    }
}
