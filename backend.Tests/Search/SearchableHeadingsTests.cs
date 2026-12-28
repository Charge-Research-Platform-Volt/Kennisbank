using KnowledgeBank.Services.Search;

namespace KnowledgeBank.Tests.Search;

public class SearchableHeadingsTests
{
    [Fact]
    public void Headings_AreCleaned_AndListedOnce()
        => Assert.Equal(
            ["Introduction", "Trust in *local* government", "Εισαγωγή"],
            LibrarySearchIndexService.GetSearchableHeadings("# **Introduction**\ntext\n## Trust in *local* government\ntext\n# INTRODUCTION\ntext\n# Εισαγωγή\ntext\n# ΕΙΣΑΓΩΓΉ"));

    [Fact]
    public void NoText_HasNoHeadings()
    {
        Assert.Empty(LibrarySearchIndexService.GetSearchableHeadings(null));
        Assert.Empty(LibrarySearchIndexService.GetSearchableHeadings("Just text"));
    }
}
