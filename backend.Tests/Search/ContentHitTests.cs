using KnowledgeBank.Services.Search;

namespace KnowledgeBank.Tests.Search;

public class ContentHitTests
{
    [Fact]
    public void AProfile_ListsWhatIsKnownBesidesTheName()
    {
        ContentHit person = new() { Id = "1", Occupation = "Historian", Aliases = ["E.H. Carr", "Ted Carr"], Description = "Wrote What Is History?" };

        Assert.Equal("Historian\nAlso known as: E.H. Carr, Ted Carr\nWrote What Is History?", person.GetProfile(formatted: false));
        Assert.Equal("", new ContentHit { Id = "2" }.GetProfile(formatted: false));
    }
}
