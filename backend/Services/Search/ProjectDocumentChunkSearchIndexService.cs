using System.Text.Json.Serialization;
using Meilisearch;
using Meilisearch.QueryParameters;
using KnowledgeBank.Models.ProjectDocuments;
using KnowledgeBank.Models;

namespace KnowledgeBank.Services.Search;

public class ProjectDocumentChunkSearchIndexService(MeilisearchClient client, FederatedSearchClient federatedSearchClient)
{
    private const string IndexName = "project-doc-chunks";

    public async Task EnsureIndexConfiguredAsync()
    {
        await client.CreateIndexAsync(IndexName, "id");
        Meilisearch.Index index = client.Index(IndexName);

        await Task.WhenAll(
            index.UpdateSearchableAttributesAsync(["chunkText"]),
            index.UpdateFilterableAttributesAsync(["documentId", "projectId", "isReference"]),
            index.UpdateEmbeddersAsync(new Dictionary<string, Embedder>
            {
                ["default"] = new Embedder { Source = EmbedderSource.UserProvided, Dimensions = 1024 }
            })
        );
    }

    public async Task IndexChunksAsync(IEnumerable<ProjectDocumentChunkDocument> documents)
    {
        var docs = documents.ToList();
        if (docs.Count == 0) return;
        await client.Index(IndexName).AddDocumentsInBatchesAsync(docs, batchSize: 500);
    }

    public async Task DeleteByDocumentIdAsync(Guid documentId)
    {
        await client.Index(IndexName).DeleteDocumentsAsync(new DeleteDocumentsQuery
        {
            Filter = $"documentId = \"{documentId}\""
        });
    }

    /// <summary>
    /// Searches within the given documents only, and returns the best matching ones, each with its own best passages.
    /// The caller passes the documents the user may view; an empty list returns nothing rather than searching every
    /// project's documents.
    /// </summary>
    public async Task<List<ProjectDocumentHit>> SearchAsync(string query, float[] queryEmbedding, IReadOnlyCollection<Guid> documentIds, int limit, int chunksPerDocument)
    {
        if (documentIds.Count == 0) return [];

        double[] vector = Array.ConvertAll(queryEmbedding, v => (double)v);
        double semanticRatio = SearchTuning.GetSemanticRatio(query);
        string filter = LibrarySearchIndexService.BuildInClause("documentId", [.. documentIds.Select(id => id.ToString())]);

        // Each document once, with its best passage. A reference list is about everything it lists, so it only counts when its words match
        FederatedSearchResult<ProjectDocumentChunkDocument> found = await federatedSearchClient.SearchAsync<ProjectDocumentChunkDocument>([
            new() { IndexUid = IndexName, Q = query, Filter = filter, FederationOptions = new FederationWeight(1 - semanticRatio) },
            new() {
                IndexUid = IndexName,
                Q = query,
                Filter = $"{filter} AND isReference = false",
                Vector = vector,
                Hybrid = new HybridSearch { Embedder = "default", SemanticRatio = 1 },
                FederationOptions = new FederationWeight(semanticRatio)
            }
        ], 0, limit, distinct: "documentId");
        if (found.Hits.Count == 0) return [];

        // One search per document, sent together: in one shared search, a long document would leave no room for the others
        List<List<ProjectDocumentChunkDocument>> passages = await federatedSearchClient.SearchEachAsync<ProjectDocumentChunkDocument>(found.Hits.Select(h => new SearchQuery
        {
            IndexUid = IndexName,
            Q = query,
            Filter = $"documentId = \"{h.DocumentId}\" AND isReference = false",
            Vector = vector,
            Hybrid = new HybridSearch { Embedder = "default", SemanticRatio = semanticRatio },
            Limit = chunksPerDocument
        }));

        // While a new version is being swapped in, a document can briefly have chunks of two versions: keep to the best one's
        return [.. found.Hits.Zip(passages, (best, others) => new ProjectDocumentHit(Guid.Parse(best.DocumentId), Guid.Parse(best.VersionId),
            [.. others.Where(c => c.VersionId == best.VersionId).Prepend(best).DistinctBy(c => c.Id).Take(chunksPerDocument)
                .Select(c => new MatchedChunk(c.ChunkText, c.StartChar, c.EndChar))]))];
    }

    public async Task DeleteByProjectIdAsync(Guid projectId)
    {
        await client.Index(IndexName).DeleteDocumentsAsync(new DeleteDocumentsQuery
        {
            Filter = $"projectId = \"{projectId}\""
        });
    }
    
    /// <summary>
    /// Rebuilds the index from Postgres, also dropping chunks whose delete never reached Meilisearch.
    /// Meilisearch runs one index's tasks in order, so the add never races the clear.
    /// </summary>
    public async Task ReplaceAllAsync(IEnumerable<ProjectDocumentChunkDocument> documents)
    {
        await client.Index(IndexName).DeleteAllDocumentsAsync();
        await IndexChunksAsync(documents);
    }
}

/// <summary>A found document with its best passages, and the version they are from</summary>
public record ProjectDocumentHit(Guid DocumentId, Guid VersionId, List<MatchedChunk> MatchedChunks);

public class ProjectDocumentChunkDocument
{
    public required string Id { get; set; }
    public required string DocumentId { get; set; }
    public required string ProjectId { get; set; }
    public required string VersionId { get; set; }
    public required int ChunkPart { get; set; }
    public required string ChunkText { get; set; }

    /// <summary>A list of references or notes, so a search can leave it out</summary>
    public bool IsReference => ReferencePassages.IsReferenceList(ChunkText);
    public int? StartChar { get; set; }
    public int? EndChar { get; set; }

    [JsonPropertyName("_vectors")]
    public Dictionary<string, float[]> Vectors { get; set; } = [];

    [JsonPropertyName("_rankingScore")]
    public double? RankingScore { get; set; }

    public static ProjectDocumentChunkDocument From(ProjectDocumentChunk chunk, Guid projectId) => new()
    {
        Id = chunk.Id.ToString(),
        DocumentId = chunk.DocumentId.ToString(),
        ProjectId = projectId.ToString(),
        VersionId = chunk.VersionId.ToString(),
        ChunkPart = chunk.ChunkPart,
        ChunkText = chunk.ChunkText,
        StartChar = chunk.StartChar,
        EndChar = chunk.EndChar,
        Vectors = new() { ["default"] = chunk.Embedding!.ToArray() }
    };
}