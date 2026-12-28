using KnowledgeBank.Services.Search;

namespace KnowledgeBank.Tests.Search;

public class ReferencePassagesTests
{
    // No heading and no word in these is used, so they stand for any language and script
    [Theory]
    [InlineData("Dahl, R. A. (1971). *Polyarchy: Participation and Opposition*. New Haven: Yale University Press. Putnam, R. D. (1993). Making Democracy Work, pp. 12-45.")]
    [InlineData("Habermas, J. (1992): Faktizität und Geltung. Frankfurt am Main: Suhrkamp. Offe, C. (2003): Demokratie und Wohlfahrtsstaat, S. 239-273.")]
    [InlineData("Rosanvallon, P. (2006). La contre-démocratie : la politique à l'âge de la défiance. Paris : Seuil. Blondiaux, L. (2008). Le nouvel esprit de la démocratie, p. 25-38.")]
    [InlineData("Sztompka, P. (1999). Zaufanie: fundament społeczeństwa. Kraków: Znak. Markowski, R. (2016). Demokracja i demokratyczne innowacje, s. 15-40.")]
    [InlineData("Setälä, M. (2017). Connecting deliberative mini-publics to representative decision making. Grönlund, K. (2014). Kansalaisraadit Suomessa, s. 101-118.")]
    [InlineData("Διαμαντόπουλος, Θ. (2001). Το κομματικό φαινόμενο. Αθήνα: Παπαζήσης. Μαυρογορδάτος, Γ. (2015). Εθνικός διχασμός, σ. 33-58.")]
    [InlineData("Кръстев, И. (2007). Стратегическа митология на прехода. София: Изток-Запад. Дайнов, Е. (2013). Политическият дебат, с. 12-31.")]
    [InlineData("³ https://oecd-opsi.org/innovations/ ⁴ See https://www.oecd.org/en/data.html (2023) ⁵ https://trends.oecd-opsi.org (2024)")]
    public void ReferenceLists_AreRecognised(string text)
    {
        Assert.True(ReferencePassages.IsReferenceList(text));
        Assert.True(ReferencePassages.IsReferenceList($"Document: A study\nSection: Whatever it's called\n\n{text}"));
    }

    [Theory]
    [InlineData("Citizens' assemblies have become more common since 2010. In many countries, members are drawn by lot, so that the group reflects the population in age, gender and education (Setälä, 2017). They meet for several weekends and present their advice to parliament.")]
    [InlineData("Tussen 2001 en 2021 daalde het vertrouwen in de politiek. In 2013 was de daling het sterkst, daarna volgde een licht herstel dat tot 2019 duurde.")]
    [InlineData("Members of the committee: A. Jansen, B. de Vries, C. Bakker, D. Smit")]
    [InlineData("")]
    public void OrdinaryText_IsNot(string text)
        => Assert.False(ReferencePassages.IsReferenceList(text));

    [Fact]
    public void Tables_DoNotCount()
        => Assert.False(ReferencePassages.IsReferenceList("The share per age group:\n\n| Age | 2001 | 2005 | 2009 |\n| --- | --- | --- | --- |\n| 12-16 | 30.1 | 30.5 | 29.4 |\n| 17-25 | 28.0 | 27.1 | 26.3 |"));

    [Fact]
    public void ContextLines_DoNotCount()
        => Assert.False(ReferencePassages.IsReferenceList("Document: Atlas 1981-2008, R. Inglehart\nSection: 1990-1999\n\nTrust in institutions declined."));

    [Fact]
    public void OnlyContentPassages_AreMarked()
    {
        ChunkSearchDocument Chunk(string type) => new()
        {
            Id = "1", ParentId = "2", ParentType = "resource", ChunkType = type, ChunkPart = 0,
            ChunkText = "Dahl, R. (1971). Polyarchy, pp. 12-45."
        };

        Assert.True(Chunk("ContentText").IsReference);
        Assert.False(Chunk("MetaData").IsReference);
    }
}
