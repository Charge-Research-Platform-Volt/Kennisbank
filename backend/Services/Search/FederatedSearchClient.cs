using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using KnowledgeBank.Utils;
using Meilisearch;

namespace KnowledgeBank.Services.Search;

/// <summary>
/// Meilisearch's federated search: several queries in one request, merged into one ranked list. The SDK (v0.21.0)
/// has it too, but without vectors, so this sends the request itself
/// </summary>
public class FederatedSearchClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private readonly HttpClient httpClient;

    public FederatedSearchClient(EnvironmentConfig config)
    {
        httpClient = new HttpClient { BaseAddress = new Uri(config.GetVariableValue(EnvironmentVariable.MEILISEARCH_URL).TrimEnd('/') + '/') };
        httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", config.GetVariableValue(EnvironmentVariable.MEILISEARCH_API_KEY));
    }

    /// <summary>Several queries merged into one ranked list, with at most one hit per value of the distinct field</summary>
    public Task<FederatedSearchResult<T>> SearchAsync<T>(IEnumerable<FederatedQuery> queries, int offset, int limit, string? distinct = null)
        => PostAsync<FederatedSearchResult<T>>(new { federation = new { offset, limit, distinct }, queries });

    /// <summary>
    /// One page of several queries merged into one ranked list, with the exact number of hits, and how many there are per
    /// value of the facets asked for (index -> fields)
    /// </summary>
    public Task<FederatedSearchResult<T>> SearchPageAsync<T>(IEnumerable<FederatedQuery> queries, int page, int hitsPerPage, Dictionary<string, string[]>? facetsByIndex = null)
        => PostAsync<FederatedSearchResult<T>>(new { federation = new { page, hitsPerPage, facetsByIndex }, queries });

    /// <summary>Several queries in one request, each with its own list of results, in the same order</summary>
    public async Task<List<List<T>>> SearchEachAsync<T>(IEnumerable<SearchQuery> queries)
        => [.. (await PostAsync<MultiSearchResponse<T>>(new { queries })).Results.Select(r => r.Hits)];

    private async Task<T> PostAsync<T>(object body)
    {
        using HttpResponseMessage response = await httpClient.PostAsJsonAsync("multi-search", body, JsonOptions);

        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Multi-search failed ({(int)response.StatusCode}): {await response.Content.ReadAsStringAsync()}");

        return (await response.Content.ReadFromJsonAsync<T>(JsonOptions))!;
    }

    private record MultiSearchResponse<T>(List<FederatedSearchResult<T>> Results);
}

/// <summary>One part of a federated search</summary>
public class FederatedQuery
{
    public required string IndexUid { get; set; }
    public required string Q { get; set; }
    public string? Filter { get; set; }
    public string? MatchingStrategy { get; set; }
    public double[]? Vector { get; set; }
    public HybridSearch? Hybrid { get; set; }
    public string[]? AttributesToCrop { get; set; }
    public int? CropLength { get; set; }
    public string[]? AttributesToHighlight { get; set; }
    public string? HighlightPreTag { get; set; }
    public string? HighlightPostTag { get; set; }
    public FederationWeight? FederationOptions { get; set; }
    /// <summary>Leaves out hits that score lower, before the weight is applied</summary>
    public double? RankingScoreThreshold { get; set; }
    public bool ShowRankingScore { get; set; } = true;
}

/// <summary>How much a part counts in the merged ranking: its scores are multiplied by this</summary>
public record FederationWeight(double Weight);

public class FederatedSearchResult<T>
{
    public List<T> Hits { get; set; } = [];
    /// <summary>The exact number of hits, only for a search by page</summary>
    public int TotalHits { get; set; }
    /// <summary>Per index, when facets were asked for</summary>
    public Dictionary<string, FederatedFacets> FacetsByIndex { get; set; } = [];
}

/// <summary>Per field, how many hits have each value</summary>
public record FederatedFacets(Dictionary<string, Dictionary<string, int>> Distribution);