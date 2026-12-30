using Meilisearch;

namespace KnowledgeBank.Services.Search;

/// <summary>
/// How much searching by meaning counts, against searching by keyword. Measured on 231 test searches (2026-12-30)
/// </summary>
public static class SearchTuning
{
    /// <summary>
    /// For every index with passages of text. Their scores by meaning nearly all lie between 0.69 and 0.84, whether a
    /// passage is relevant or not. The distribution makes Meilisearch spread those from 0 to 1, like scores by keyword,
    /// so the two can be compared. 0.78 is a partly relevant passage, and becomes 0.5
    /// </summary>
    public static Dictionary<string, Embedder> PassageEmbedders => new()
    {
        ["default"] = new Embedder { Source = EmbedderSource.UserProvided, Dimensions = 1024, Distribution = new EmbedderDistribution(0.78, 0.08) }
    };

    /// <summary>For searching passages of text, in the indexes that use <see cref="PassageEmbedders"/></summary>
    public static double GetPassageSemanticRatio(string query) => CountWords(query) <= 2 ? 0.5 : 0.6;

    /// <summary>For searching library entries: titles, descriptions and names</summary>
    public static double GetSemanticRatio(string query) => CountWords(query) switch
    {
        <= 2 => 0.3,
        <= 6 => 0.5,
        _ => 0.7
    };

    /// <summary>How much alike two resources have to be to be offered as similar. Every resource in the test library kept at least one</summary>
    public const float SimilarResourceThreshold = 0.5f;

    private static int CountWords(string query) => query.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
}
