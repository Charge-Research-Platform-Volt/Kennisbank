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

    public async Task<FederatedSearchResult<T>> SearchAsync<T>(IEnumerable<FederatedQuery> queries, int offset, int limit)
    {
        using HttpResponseMessage response = await httpClient.PostAsJsonAsync("multi-search", new { federation = new { offset, limit }, queries }, JsonOptions);

        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Federated search failed ({(int)response.StatusCode}): {await response.Content.ReadAsStringAsync()}");

        return (await response.Content.ReadFromJsonAsync<FederatedSearchResult<T>>(JsonOptions))!;
    }
}

/// <summary>One part of a federated search</summary>
public class FederatedQuery
{
    public required string IndexUid { get; set; }
    public required string Q { get; set; }
    public string? Filter { get; set; }
    public double[]? Vector { get; set; }
    public HybridSearch? Hybrid { get; set; }
    public bool ShowRankingScore { get; set; } = true;
}

public class FederatedSearchResult<T>
{
    public List<T> Hits { get; set; } = [];
    public int EstimatedTotalHits { get; set; }
}