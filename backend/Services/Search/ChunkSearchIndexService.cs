using System.Text.Json.Serialization;
using Meilisearch;
using Meilisearch.QueryParameters;
using KnowledgeBank.Models;

namespace KnowledgeBank.Services.Search;

public class ChunkSearchIndexService(MeilisearchClient client, FederatedSearchClient federatedSearchClient)
{
    private const string IndexName = "chunks";

    private const int CropLength = 30;
    private const string HighlightPreTag = "\u0001";
    private const string HighlightPostTag = "\u0002";
    private static readonly string[] CropFields = ["chunkText", "description"];
    private static readonly string[] HighlightFields = ["chunkText", "description", "occupation", "aliases"];

    public async Task EnsureIndexConfiguredAsync()
    {
        await client.CreateIndexAsync(IndexName, "id");
        Meilisearch.Index index = client.Index(IndexName);

        await Task.WhenAll(
            index.UpdateSearchableAttributesAsync(["chunkText"]),
            index.UpdateFilterableAttributesAsync(["parentId", "parentType", "chunkType", "isReference"]),
            index.UpdateEmbeddersAsync(SearchTuning.PassageEmbedders)
        );
    }

    public async Task IndexChunksAsync(IEnumerable<ChunkSearchDocument> documents)
    {
        var docs = documents.ToList();
        if (docs.Count == 0) return;
        await client.Index(IndexName).AddDocumentsInBatchesAsync(docs, batchSize: 500);
    }

    public async Task DeleteByParentIdAsync(Guid parentId)
    {
        await client.Index(IndexName).DeleteDocumentsAsync(new DeleteDocumentsQuery
        {
            Filter = $"parentId = \"{parentId}\""
        });
    }

    public async Task<int> DeleteOrphanedAsync(HashSet<Guid> validResourceIds)
    {
        List<ChunkParentRef> all = [];
        int offset = 0;
        const int pageSize = 1000;

        while (true)
        {
            var page = await client.Index(IndexName).GetDocumentsAsync<ChunkParentRef>(new DocumentsQuery
            {
                Limit = pageSize,
                Offset = offset,
                Fields = ["id", "parentId"]
            });

            List<ChunkParentRef> results = page.Results.ToList();
            all.AddRange(results);

            if (results.Count < pageSize) break;
            offset += pageSize;
        }

        List<string> orphanIds = all
            .Where(d => !validResourceIds.Contains(Guid.Parse(d.ParentId)))
            .Select(d => d.Id)
            .ToList();

        if (orphanIds.Count == 0) return 0;

        await client.Index(IndexName).DeleteDocumentsAsync(orphanIds);
        return orphanIds.Count;
    }

    public async Task<List<(Guid ResourceId, float Score)>> RecommendSimilarAsync(Guid resourceId, int limit, float scoreThreshold)
    {
        var ownResult = (SearchResult<ChunkVectorDoc>)await client.Index(IndexName).SearchAsync<ChunkVectorDoc>("", new SearchQuery
        {
            Filter = $"parentId = \"{resourceId}\"",
            RetrieveVectors = true,
            Limit = 1000
        });

        List<float[]> ownVectors = ownResult.Hits
            .Select(h => h.Vectors?.GetValueOrDefault("default")?.Embeddings?.FirstOrDefault())
            .Where(v => v != null)
            .Select(v => v!)
            .ToList();

        if (ownVectors.Count == 0) return [];

        float[] avgVector = new float[ownVectors[0].Length];
        foreach (float[] v in ownVectors)
            for (int i = 0; i < avgVector.Length; i++)
                avgVector[i] += v[i];
        for (int i = 0; i < avgVector.Length; i++)
            avgVector[i] /= ownVectors.Count;

        var result = (SearchResult<ChunkSearchDocument>)await client.Index(IndexName).SearchAsync<ChunkSearchDocument>("", new SearchQuery
        {
            Vector = Array.ConvertAll(avgVector, v => (double)v),
            Hybrid = new HybridSearch { Embedder = "default", SemanticRatio = 1.0 },
            Filter = $"parentType = \"resource\" AND NOT (parentId = \"{resourceId}\")",
            Distinct = "parentId",
            ShowRankingScore = true,
            Limit = limit
        });

        return result.Hits
            .Where(h => (h.RankingScore ?? 0) >= scoreThreshold)
            .Select(h => (Guid.Parse(h.ParentId), (float)(h.RankingScore ?? 0)))
            .ToList();
    }

    /// <summary>
    /// Searches the whole library: passages by keyword and by meaning, and persons and organisations by keyword. By
    /// meaning, they only take part when the type filter asks for them, and only with an occupation or description
    /// </summary>
    public async Task<List<ChunkSearchResult>> SearchAsync(string query, float[] queryEmbedding, int limit, Guid[]? onlyIds = null, string? typeFilter = null, Guid[]? excludeIds = null, int chunksPerParent = 3, bool crop = true)
    {
        double[] vector = Array.ConvertAll(queryEmbedding, v => (double)v);
        string? type = typeFilter is "resource" or "person" or "organisation" ? typeFilter : null;
        double semanticRatio = SearchTuning.GetPassageSemanticRatio(query);

        List<FederatedQuery> queries = [];

        if (type is null or "resource")
        {
            string? filter = BuildFilter("parentId", onlyIds, excludeIds, "parentType = \"resource\"");
            queries.Add(BuildPart(IndexName, query, filter, 1 - semanticRatio, null, crop));
            // A reference list is about everything it lists, so it only counts when its words match
            queries.Add(BuildPart(IndexName, query, $"{filter} AND isReference = false", semanticRatio, vector, crop));
        }

        if (type != "resource")
        {
            string? filter = BuildFilter("id", onlyIds, excludeIds, type == null ? null : $"type = \"{type}\"");
            queries.Add(BuildPart(LibrarySearchIndexService.EntitiesIndex, query, filter, 1 - semanticRatio, null, crop));
            if (type != null) queries.Add(BuildPart(LibrarySearchIndexService.EntitiesIndex, query, LibrarySearchIndexService.WithProfile(filter), semanticRatio, vector, crop, SearchTuning.ProfileThreshold));
        }

        // Each resource once, with its best passage. Persons and organisations have no parentId and are all kept
        FederatedSearchResult<ContentHit> found = await federatedSearchClient.SearchAsync<ContentHit>(queries, 0, limit, distinct: "parentId");
        Dictionary<string, List<ContentHit>> passages = await FindPassagesAsync(query, vector, semanticRatio, found.Hits, chunksPerParent, crop);

        return [.. found.Hits.Select(h => new ChunkSearchResult
        {
            ParentId = Guid.Parse(h.ParentId ?? h.Id),
            MatchedChunks = h.ParentId == null
                ? h.GetProfile(crop) is { Length: > 0 } profile ? [new MatchedChunk(profile)] : []
                : [.. passages.GetValueOrDefault(h. ParentId, []).Prepend(h).DistinctBy(c => c.Id).Take(chunksPerParent).Select(c => new MatchedChunk(c.GetText(crop), c.StartChar, c.EndChar))],
            Score = (float)(h.RankingScore ?? 0)
        })];
    }

    /// <summary>
    /// The best passages of each found resource. One search per resource, sent together: in one shared search, a resource
    /// with many good passages would leave no room for the others
    /// </summary>
    private async Task<Dictionary<string, List<ContentHit>>> FindPassagesAsync(string query, double[] vector, double semanticRatio, List<ContentHit> found, int chunksPerParent, bool crop)
    {
        string[] resourceIds = [.. found.Where(h => h.ParentId != null).Select(h => h.ParentId!)];
        if (resourceIds.Length == 0 || chunksPerParent == 1) return [];

        List<List<ContentHit>> results = await federatedSearchClient.SearchEachAsync<ContentHit>(resourceIds.Select(id => new SearchQuery
        {
            IndexUid = IndexName,
            Q = query,
            Filter = $"parentId = \"{id}\" AND isReference = false",
            Vector = vector,
            Hybrid = new HybridSearch { Embedder = "default", SemanticRatio = semanticRatio },
            AttributesToCrop = crop ? CropFields : null,
            CropLength = crop ? CropLength : null,
            AttributesToHighlight = crop ? HighlightFields : null,
            HighlightPreTag = crop ? HighlightPreTag : null,
            HighlightPostTag = crop ? HighlightPostTag : null,
            Limit = chunksPerParent
        }));

        return resourceIds.Zip(results).ToDictionary(x => x.First, x => x.Second);
    }

    private static FederatedQuery BuildPart(string index, string query, string? filter, double weight, double[]? vector, bool crop, double? threshold = null)
        => new()
        {
            IndexUid = index,
            Q = query,
            Filter = filter,
            Vector = vector,
            Hybrid = vector == null ? null : new HybridSearch { Embedder = "default", SemanticRatio = 1 },
            FederationOptions = new FederationWeight(weight),
            RankingScoreThreshold = threshold,
            // Cropped, highlighted snippets are for the search page. The chat needs the whole passage
            AttributesToCrop = crop ? CropFields : null,
            CropLength = crop ? CropLength : null,
            AttributesToHighlight = crop ? HighlightFields : null,
            HighlightPreTag = crop ? HighlightPreTag : null,
            HighlightPostTag = crop ? HighlightPostTag : null
        };

    private static string? BuildFilter(string idField, Guid[]? onlyIds, Guid[]? excludeIds, string? typeClause)
    {
        List<string> clauses = [];

        if (typeClause != null) clauses.Add(typeClause);
        if (onlyIds?.Length > 0) clauses.Add(LibrarySearchIndexService.BuildInClause(idField, [.. onlyIds.Select(id => id.ToString())]));
        if (excludeIds?.Length > 0) clauses.Add($"NOT ({LibrarySearchIndexService.BuildInClause(idField, [.. excludeIds.Select(id => id.ToString())])})");

        return clauses.Count > 0 ? string.Join(" AND ", clauses) : null;
    }
}

public class ChunkSearchDocument
{
    public required string Id { get; set; }
    public required string ParentId { get; set; }
    public required string ParentType { get; set; }
    public required string ChunkType { get; set; }
    public required int ChunkPart { get; set; }
    public required string ChunkText { get; set; }
    /// <summary>A list of references or notes, so a search can leave it out</summary>
    public bool IsReference => ChunkType == nameof(Services.AI.ChunkType.ContentText) && ReferencePassages.IsReferenceList(ChunkText);
    public int? StartChar { get; set; }
    public int? EndChar { get; set; }

    [JsonPropertyName("_vectors")]
    public Dictionary<string, float[]> Vectors { get; set; } = [];

    [JsonPropertyName("_rankingScore")]
    public double? RankingScore { get; set; }
}

/// <summary>A search hit: a passage of a resource (with a ParentId), or a person or organisation (without)</summary>
public class ContentHit
{
    public required string Id { get; set; }
    public string? ParentId { get; set; }

    public string ChunkText { get; set; } = "";
    public int? StartChar { get; set; }
    public int? EndChar { get; set; }

    public string? Description { get; set; }
    public string? Occupation { get; set; }
    public List<string> Aliases { get; set; } = [];

    [JsonPropertyName("_formatted")]
    public FormattedHit? Formatted { get; set; }

    [JsonPropertyName("_rankingScore")]
    public double? RankingScore { get; set; }

    public string GetText(bool formatted) => formatted ? Formatted?.ChunkText ?? ChunkText : ChunkText;

    /// <summary>What we know about a person or organisation besides the name, empty when that's nothing</summary>
    public string GetProfile(bool formatted)
    {
        string? occupation = formatted ? Formatted?.Occupation ?? Occupation : Occupation;
        string? description = formatted ? Formatted?.Description ?? Description : Description;
        List<string> aliases = formatted ? Formatted?.Aliases ?? Aliases : Aliases;

        return string.Join("\n", new[]
        {
            occupation,
            aliases.Count > 0 ? $"Also known as: {string.Join(", ", aliases)}" : null,
            description
        }.Where(line => !string.IsNullOrWhiteSpace(line)));
    }
}

public class FormattedHit
{
    public string? ChunkText { get; set; }
    public string? Description { get; set; }
    public string? Occupation { get; set; }
    public List<string>? Aliases { get; set; }
}

public class ChunkSearchResult
{
    public required Guid ParentId { get; set; }
    public required List<MatchedChunk> MatchedChunks { get; set; }
    public required float Score { get; set; }
}

public class ChunkParentRef
{
    public required string Id { get; set; }
    public required string ParentId { get; set; }
}

public class ChunkVectorDoc
{
    [JsonPropertyName("_vectors")]
    public Dictionary<string, VectorDetail>? Vectors { get; set; }
}

public class VectorDetail
{
    public required float[][] Embeddings { get; set; }
}