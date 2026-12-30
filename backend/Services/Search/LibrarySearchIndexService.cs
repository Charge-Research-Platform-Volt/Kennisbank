using System.Text.Json.Serialization;
using KnowledgeBank.Data;
using KnowledgeBank.Models;
using KnowledgeBank.Services.AI;
using Meilisearch;
using Meilisearch.QueryParameters;
using Microsoft.EntityFrameworkCore;

namespace KnowledgeBank.Services.Search;

/// <summary>
/// The library's items in two indexes: resources in "documents", persons and organisations in "entities". Their fields,
/// filters and semantic scores differ, and Meilisearch's settings are per index
/// </summary>
public class LibrarySearchIndexService(MeilisearchClient client, FederatedSearchClient federatedSearchClient, IDbContextFactory<DatabaseContext> dbFactory)
{
    private const string DocumentsIndex = "documents";
    internal const string EntitiesIndex = "entities";

    private static readonly string[] EntityTypes = ["person", "organisation"];

    // Without a full match, a name keeps its rarest words, so "Chris P. Bacon" finds the other Bacons, not every Chris
    private const string NameMatching = "frequency";

    public async Task EnsureIndexConfiguredAsync()
    {
        await Task.WhenAll(
            // The order matters: a match in title counts more than one in the description, and headings count least
            ConfigureAsync(DocumentsIndex,
                searchable: ["title", "description", "headings"],
                filterable: ["type", "typeId", "journalId", "tagIds", "regionIds", "publicationDateTimestamp"]),
            ConfigureAsync(EntitiesIndex,
                searchable: ["name", "aliases", "description", "occupation", "website", "emailAddress"],
                filterable: ["type", "id", "hasProfile", "parentId"])
        );
    }

    private async Task ConfigureAsync(string indexName, string[] searchable, string[] filterable)
    {
        await client.CreateIndexAsync(indexName, "id");
        Meilisearch.Index index = client.Index(indexName);

        await Task.WhenAll(
            index.UpdateSearchableAttributesAsync(searchable),
            index.UpdateFilterableAttributesAsync(filterable),
            index.UpdateEmbeddersAsync(new Dictionary<string, Embedder>
            {
                ["default"] = new Embedder { Source = EmbedderSource.UserProvided, Dimensions = 1024 }
            })
        );
    }

    public Task UpdateResourceVectorAsync(Guid id, float[] vector) => UpdateVectorAsync(DocumentsIndex, id, vector);
    public Task UpdateEntityVectorAsync(Guid id, float[] vector) => UpdateVectorAsync(EntitiesIndex, id, vector);

    private async Task UpdateVectorAsync(string indexName, Guid id, float[] vector)
    {
        await client.Index(indexName).UpdateDocumentsAsync(new[]
        {
            new { id = id.ToString(), _vectors = new Dictionary<string, float[]> { ["default"] = vector }}
        });
    }

    public async Task SyncResourceAsync(Guid id)
    {
        await using DatabaseContext db = await dbFactory.CreateDbContextAsync();

        Resource? resource = await db.Resources
            .Include(r => r.ResourceTagRelations!)
            .Include(r => r.ResourceRegionRelations!)
            .FirstOrDefaultAsync(r => r.Id == id);

        if (resource == null || resource.Trashed)
        {
            await client.Index(DocumentsIndex).DeleteOneDocumentAsync(id.ToString());
            return;
        }

        float[]? vector = await db.ResourceChunks
            .Where(c => c.ResourceId == id && c.ChunkType == ChunkType.MetaData && c.Embedding != null)
            .Select(c => c.Embedding!.ToArray())
            .FirstOrDefaultAsync();

        string? text = await db.ResourceTexts.Where(t => t.ResourceId == id).Select(t => t.Text).FirstOrDefaultAsync();

        DocumentSearchDocument doc = new()
        {
            Id = resource.Id.ToString(),
            Title = resource.Title,
            Description = resource.Description,
            Headings = GetSearchableHeadings(text),
            TypeId = resource.TypeId?.ToString(),
            JournalId = resource.JournalId?.ToString(),
            TagIds = resource.ResourceTagRelations?.Select(r => r.TagId.ToString()).ToArray() ?? [],
            RegionIds = resource.ResourceRegionRelations?.Select(r => r.RegionId.ToString()).ToArray() ?? [],
            PublicationDateTimestamp = resource.PublicationDate.HasValue ? new DateTimeOffset(resource.PublicationDate.Value).ToUnixTimeSeconds() : null,
            Vectors = new() { ["default"] = vector }
        };

        await client.Index(DocumentsIndex).AddDocumentsAsync([doc]);
    }

    /// <summary>A text's own headings, each once.</summary>
    internal static string[] GetSearchableHeadings(string? text)
        => string.IsNullOrEmpty(text) ? [] : [.. IngestionService.FindHeadings(text)
            .Select(h => h.Heading.Trim(' ', '*', '_'))
            .Where(h => h.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)];

    public async Task SyncPersonAsync(Guid id)
    {
        await using DatabaseContext db = await dbFactory.CreateDbContextAsync();

        Person? person = await db.Persons.FirstOrDefaultAsync(p => p.Id == id);

        if (person == null || person.Trashed)
        {
            await DeleteEntityAsync(id);
            return;
        }

        await client.Index(EntitiesIndex).AddDocumentsAsync([new EntitySearchDocument 
        {
            Id = person.Id.ToString(),
            Type = "person",
            Name = person.Name,
            Description = person.Description,
            Aliases = person.Aliases,
            Occupation = person.Occupation,
            EmailAddress = person.EmailAddress,
            Vectors = new () { ["default"] = await GetEntityVectorAsync(db, id) }
        }]);
    }

    public async Task SyncOrganisationAsync(Guid id)
    {
        await using DatabaseContext db = await dbFactory.CreateDbContextAsync();

        Organisation? org = await db.Organisations.FirstOrDefaultAsync(o => o.Id == id);

        if (org == null || org.Trashed)
        {
            await DeleteEntityAsync(id);
            return;
        }

        await client.Index(EntitiesIndex).AddDocumentsAsync([new EntitySearchDocument 
        {
            Id = org.Id.ToString(),
            Type = "organisation",
            Name = org.Name,
            Description = org.Description,
            Aliases = org.Aliases,
            Website = org.Website,
            EmailAddress = org.EmailAddress,
            Vectors = new() { ["default"] = await GetEntityVectorAsync(db, id) }
        }]);
    }

    private static Task<float[]?> GetEntityVectorAsync(DatabaseContext db, Guid id)
        => db.EntityChunks
            .Where(c => c.EntityId == id && c.ChunkType == ChunkType.MetaData && c.Embedding != null)
            .Select(c => c.Embedding!.ToArray())
            .FirstOrDefaultAsync();

    public async Task DeleteEntityAsync(Guid id)
        => await client.Index(EntitiesIndex).DeleteOneDocumentAsync(id.ToString());

    public async Task<int> DeleteOrphanedAsync(HashSet<Guid> validResourceIds, HashSet<Guid> validEntityIds)
        => await DeleteOrphanedAsync(DocumentsIndex, validResourceIds) + await DeleteOrphanedAsync(EntitiesIndex, validEntityIds);

    private async Task<int> DeleteOrphanedAsync(string indexName, HashSet<Guid> validIds)
    {
        List<LibraryIdRef> all = [];
        int offset = 0;
        const int pageSize = 1000;

        while (true)
        {
            var page = await client.Index(indexName).GetDocumentsAsync<LibraryIdRef>(new DocumentsQuery
            {
                Limit = pageSize,
                Offset = offset,
                Fields = ["id"]
            });

            List<LibraryIdRef> results = page.Results.ToList();
            all.AddRange(results);

            if (results.Count < pageSize) break;
            offset += pageSize;
        }

        List<string> orphanIds = all
            .Where(d => !validIds.Contains(Guid.Parse(d.Id)))
            .Select(d => d.Id)
            .ToList();

        if (orphanIds.Count == 0) return 0;

        await client.Index(indexName).DeleteDocumentsAsync(orphanIds);
        return orphanIds.Count;
    }

    public async Task<(Guid[] Ids, int TotalCount)> SearchAsync(string query, LibraryFilterOptions? filterOptions, int page, int pageSize, float[]? queryEmbedding = null)
    {
        var (hits, totalCount) = await SearchIndexesAsync(query, filterOptions, page, pageSize, queryEmbedding);
        return ([.. hits.Select(h => Guid.Parse(h.Id))], totalCount);
    }

    public async Task<List<(Guid Id, string Type, float Score)>> SearchWithScoresAsync(string query, LibraryFilterOptions? filterOptions, int limit, float[]? queryEmbedding = null)
    {
        var (hits, _) = await SearchIndexesAsync(query, filterOptions, 1, limit, queryEmbedding);
        return [.. hits.Select(h => (Guid.Parse(h.Id), h.Type, (float)(h.RankingScore ?? 0)))];
    }

    private async Task<(IReadOnlyCollection<LibraryHit> Hits, int TotalCount)> SearchIndexesAsync(string query, LibraryFilterOptions? filterOptions, int page, int pageSize, float[]? queryEmbedding)
    {
        List<(string Index, string? Filter)> targets = GetTargets(filterOptions);

        // Only persons and/or organisations: those are also searched by meaning
        if (targets is [(EntitiesIndex, var entityFilter)])
        {
            var entities = (SearchResult<LibraryHit>)await client.Index(EntitiesIndex).SearchAsync<LibraryHit>(query, new SearchQuery
            {
                Filter = entityFilter,
                Vector = queryEmbedding == null ? null : Array.ConvertAll(queryEmbedding, v => (double)v),
                Hybrid = queryEmbedding == null ? null : new HybridSearch { Embedder = "default", SemanticRatio = SearchTuning.GetSemanticRatio(query) },
                MatchingStrategy = NameMatching,
                ShowRankingScore = true,
                Offset = (page - 1) * pageSize,
                Limit = pageSize
            });

            return (entities.Hits, entities.EstimatedTotalHits);
        }

        FederatedSearchResult<LibraryHit> found = await federatedSearchClient.SearchPageAsync<LibraryHit>(BuildParts(query, targets, queryEmbedding), page, pageSize);
        return (found.Hits, found.TotalHits);
    }

    /// <summary>
    /// The searches that Meilisearch merges into one ranked list: documents by keyword and by meaning, each only when it
    /// matches well enough, and persons and organisations by keyword. By meaning, any name looks a bit like any query
    /// </summary>
    private static List<FederatedQuery> BuildParts(string query, List<(string Index, string? Filter)> targets, float[]? queryEmbedding)
    {
        double semanticRatio = SearchTuning.GetSemanticRatio(query);
        List<FederatedQuery> parts = [];

        foreach ((string index, string? filter) in targets)
        {
            bool documents = index == DocumentsIndex;

            parts.Add(new()
            {
                IndexUid = index,
                Q = query,
                Filter = filter,
                MatchingStrategy = documents ? null : NameMatching,
                RankingScoreThreshold = documents ? SearchTuning.LibraryWordsThreshold : null,
                FederationOptions = new FederationWeight(1 - semanticRatio)
            });

            if (documents && queryEmbedding != null)
            {
                parts.Add(new()
                {
                    IndexUid = index,
                    Q = query,
                    Filter = filter,
                    Vector = Array.ConvertAll(queryEmbedding, v => (double)v),
                    Hybrid = new HybridSearch { Embedder = "default", SemanticRatio = 1 },
                    RankingScoreThreshold = SearchTuning.LibraryMeaningThreshold,
                    FederationOptions = new FederationWeight(semanticRatio)
                });
            }
        }

        return parts;
    }

    /// <summary>
    /// Persons whose occupation or description fits the query. Most persons are only a name, which says nothing about
    /// what they know, so those are left out
    /// </summary>
    public async Task<List<(Guid Id, float Score)>> SearchPersonProfilesAsync(string query, float[] queryEmbedding, int limit, Guid[]? onlyIds = null)
    {
        string filter = "type = \"person\" AND hasProfile = true";
        if (onlyIds?.Length > 0) filter += $" AND {BuildInClause("id", [.. onlyIds.Select(id => id.ToString())])}";

        var result = (SearchResult<LibraryHit>)await client.Index(EntitiesIndex).SearchAsync<LibraryHit>(query, new SearchQuery
        {
            Filter = filter,
            Vector = Array.ConvertAll(queryEmbedding, v => (double)v),
            Hybrid = new HybridSearch { Embedder = "default", SemanticRatio = SearchTuning.GetSemanticRatio(query) },
            AttributesToSearchOn = ["description", "occupation"],
            ShowRankingScore = true,
            Limit = limit
        });

        return [.. result.Hits.Select(h => (Guid.Parse(h.Id), (float)(h.RankingScore ?? 0)))];
    }

    /// <summary>How many items of each type a search over all types finds, whatever types are selected</summary>
    public async Task<Dictionary<string, int>> GetTypeFacetsAsync(string query, LibraryFilterOptions? filterOptions, float[]? queryEmbedding = null)
    {
        List<(string Index, string? Filter)> targets = [(DocumentsIndex, BuildDocumentFilter(filterOptions)), (EntitiesIndex, null)];

        FederatedSearchResult<LibraryHit> found = await federatedSearchClient.SearchPageAsync<LibraryHit>(BuildParts(query, targets, queryEmbedding), 1, 1,
            facetsByIndex: targets.ToDictionary(t => t.Index, _ => new[] { "type" }));

        return found.FacetsByIndex.Values
            .SelectMany(f => f.Distribution.GetValueOrDefault("type") ?? [])
            .ToDictionary(kv => kv.Key, kv => kv.Value);
    }

    /// <summary>The indexes to search for the wanted types, each with its own filter. No (known) types means everything</summary>
    internal static List<(string Index, string? Filter)> GetTargets(LibraryFilterOptions? options)
    {
        string[] types = options?.TypeFilter?.Where(t => t == "resource" || EntityTypes.Contains(t)).Distinct().ToArray() ?? [];
        string[] entityTypes = [.. types.Where(EntityTypes.Contains)];

        List<(string Index, string? Filter)> targets = [];

        if (types.Length == 0 || types.Contains("resource"))
            targets.Add((DocumentsIndex, BuildDocumentFilter(options)));

        if (types.Length == 0 || entityTypes.Length > 0)
            targets.Add((EntitiesIndex, entityTypes.Length == 1 ? $"type = \"{entityTypes[0]}\"" : null));

        return targets;
    }

    // Filter values come straight from the request and are inserted into the filter string, so only well-formed GUIDs
    // are allowed through
    private static string[] ValidIds(string[]? ids)
        => ids?.Select(id => Guid.TryParse(id, out Guid guid) ? guid.ToString() : null).OfType<string>().ToArray() ?? [];

    /// <summary>The filters on dates, tags, regions, types, and journals. Only resources have those, so persons and organisations always pass</summary>
    internal static string? BuildDocumentFilter(LibraryFilterOptions? options)
    {
        if (options == null) return null;

        List<string> clauses = [];

        string[] tagIds = ValidIds(options.TagFilter);
        string[] regionIds = ValidIds(options.RegionFilter);
        string[] resourceTypeIds = ValidIds(options.ResourceTypeFilter);
        string[] journalIds = ValidIds(options.JournalFilter);

        if (!string.IsNullOrEmpty(options.PubdateMin) && DateTime.TryParse(options.PubdateMin, out var minDate))
            clauses.Add($"(publicationDateTimestamp IS NULL OR publicationDateTimestamp >= {new DateTimeOffset(DateTime.SpecifyKind(minDate, DateTimeKind.Utc)).ToUnixTimeSeconds()})");

        if (!string.IsNullOrEmpty(options.PubdateMax) && DateTime.TryParse(options.PubdateMax, out var maxDate))
            clauses.Add($"(publicationDateTimestamp IS NULL OR publicationDateTimestamp <= {new DateTimeOffset(DateTime.SpecifyKind(maxDate, DateTimeKind.Utc)).ToUnixTimeSeconds()})");

        if (tagIds.Length > 0)
            clauses.Add(BuildRelationClause("tagIds", tagIds, options.TagFilterMode));

        if (regionIds.Length > 0)
            clauses.Add(BuildRelationClause("regionIds", regionIds, options.RegionFilterMode));

        if (resourceTypeIds.Length > 0)
            clauses.Add(BuildInClause("typeId", resourceTypeIds));

        if (journalIds.Length > 0)
            clauses.Add(BuildInClause("journalId", journalIds));

        return clauses.Count > 0 ? string.Join(" AND ", clauses) : null;
    }

    private static string BuildRelationClause(string field, string[] ids, string? mode)
        => mode?.Equals("all", StringComparison.OrdinalIgnoreCase) == true
            ? string.Join(" AND ", ids.Select(id => $"{field} = \"{id}\""))
            : BuildInClause(field, ids);

    internal static string BuildInClause(string field, string[] ids)
        => $"{field} IN [{string.Join(", ", ids.Select(id => $"\"{id}\""))}]";
}

public class DocumentSearchDocument
{
    public required string Id { get; set; }
    public string Type => "resource";
    public required string Title { get; set; }
    public string? Description { get; set; }
    public string[] Headings { get; set; } = [];
    public string? TypeId { get; set; }
    public string? JournalId { get; set; }
    public string[] TagIds { get; set; } = [];
    public string[] RegionIds { get; set; } = [];
    public long? PublicationDateTimestamp { get; set; }

    [JsonPropertyName("_vectors")]
    public Dictionary<string, float[]?> Vectors { get; set; } = [];
}

public class EntitySearchDocument
{
    public required string Id { get; set; }
    public required string Type { get; set; }
    public required string Name { get; set; }
    public string? Description { get; set; }
    public List<string> Aliases { get; set; } = [];
    public string? Occupation { get; set; }
    /// <summary>Whether there's more to it than a name</summary>
    public bool HasProfile => !string.IsNullOrWhiteSpace(Description) || !string.IsNullOrWhiteSpace(Occupation);
    public string? Website { get; set; }
    public string? EmailAddress { get; set; }

    [JsonPropertyName("_vectors")]
    public Dictionary<string, float[]?> Vectors { get; set; } = [];
}

/// <summary>What a search in either index returns, the rest comes from Postgres</summary>
public class LibraryHit
{
    public required string Id { get; set; }
    public required string Type { get; set; }

    [JsonPropertyName("_rankingScore")]
    public double? RankingScore { get; set; }
}

public class LibraryIdRef
{
    public required string Id { get; set; }
}