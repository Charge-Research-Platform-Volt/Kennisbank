using System.Net;
using System.Net.Http.Json;
using KnowledgeBank.Data;
using KnowledgeBank.IntegrationTests.Infrastructure;
using KnowledgeBank.Models;
using KnowledgeBank.Models.ProjectDocuments;
using KnowledgeBank.Services.AI;
using KnowledgeBank.Services.Domain;
using KnowledgeBank.Services.Search;
using KnowledgeBank.Services.Vector;
using KnowledgeBank.Tests.Helpers;
using KnowledgeBank.Utils;
using Meilisearch;
using Meilisearch.QueryParameters;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace KnowledgeBank.IntegrationTests;

/// <summary>
/// The background pipeline after an upload: preview conversion, text extraction and indexing of the latest
/// version. Word files throughout, since they're extracted locally; PDFs only where the test fakes their OCR pages.
/// </summary>
[Collection(KennisbankCollection.Name)]
public class ProjectDocumentPipelineTests(KennisbankFixture fixture)
{
    private string BucketName => fixture.Services.GetRequiredService<EnvironmentConfig>().GetVariableValue(EnvironmentVariable.S3_BUCKET_NAME);

    [Fact]
    public async Task Docx_GetsAPreview_ExtractedText_AndSearchableChunks()
    {
        var (creator, _) = await fixture.LoginAsNewUserAsync();
        Guid projectId = await creator.CreateProjectAsync();
        string marker = Api.Unique("Budget overrun in phase two");
        byte[] docx = TestDocuments.Docx("Minutes of the steering group", marker);

        Guid documentId = await creator.CreateProjectDocumentAsync(projectId, fileName: "minutes.docx", content: docx);
        ProjectDocumentVersion version = await WaitForPipelineAsync(await LatestVersionIdAsync(documentId));

        Assert.Equal(EmbeddingStatus.Completed, version.PreviewStatus);
        Assert.Equal(EmbeddingStatus.Completed, version.EmbeddingStatus);
        Assert.Equal(docx.Length, version.SizeBytes);
        Assert.Contains(marker, version.ExtractedText);

        HttpResponseMessage preview = await creator.GetAsync($"/project-documents/{documentId}/versions/{version.Id}/preview");
        await Api.EnsureAsync(preview, HttpStatusCode.OK);
        Assert.Equal("application/pdf", preview.Content.Headers.ContentType?.MediaType);
        Assert.Equal(FakeAiServer.ConvertedPdf, await preview.Content.ReadAsByteArrayAsync());

        List<ProjectDocumentChunk> chunks = await ChunksAsync(documentId);
        Assert.NotEmpty(chunks);
        Assert.All(chunks, c => Assert.Equal(version.Id, c.VersionId));
        Assert.Contains(chunks, c => c.ChunkText.Contains(marker));

        // Like library chunks: the title for context, and the chunk's place in the stored text. Word files have no pages
        Assert.All(chunks, c => Assert.StartsWith("Document: ", c.ChunkText));
        Assert.All(chunks, c => Assert.EndsWith(version.ExtractedText![c.StartChar!.Value..c.EndChar!.Value], c.ChunkText));
        Assert.Null(version.PageStarts);

        await Api.WaitUntilAsync(async () => (await MeiliChunksAsync(documentId)).Count == chunks.Count, "chunks in Meilisearch");
        Assert.All(await MeiliChunksAsync(documentId), c => Assert.Equal(projectId.ToString(), c.ProjectId));

        // Search only looks inside the documents it's given
        ProjectDocumentChunkSearchIndexService search = fixture.Services.CreateScope().ServiceProvider.GetRequiredService<ProjectDocumentChunkSearchIndexService>();
        float[] embedding = FakeAiServer.VectorFor(marker);
        ProjectDocumentHit hit = Assert.Single(await search.SearchAsync(marker, embedding, [documentId], limit: 8, chunksPerDocument: 3));
        Assert.Equal((documentId, version.Id), (hit.DocumentId, hit.VersionId));
        Assert.Contains(marker, hit.MatchedChunks[0].Text);
        Assert.Empty(await search.SearchAsync(marker, embedding, [Guid.NewGuid()], limit: 8, chunksPerDocument: 3));
        Assert.Empty(await search.SearchAsync(marker, embedding, [], limit: 8, chunksPerDocument: 3));
    }

    [Fact]
    public async Task Pdf_KeepsItsPages_AndMarksReferenceLists()
    {
        var (creator, _) = await fixture.LoginAsNewUserAsync();
        Guid projectId = await creator.CreateProjectAsync();
        string body = string.Join("\n\n", Enumerable.Range(1, 30).Select(i => $"Residents discussed proposal {i} with the municipality and agreed on the next step."));
        string references = string.Join("\n\n", Enumerable.Range(1, 30).Select(i => $"Dahl, R. A. (19{40 + i}). Democracy and its critics, {i}(2), pp. {i}-{i + 20}."));
        Guid documentId;
        ProjectDocumentVersion version;

        fixture.Ai.OcrPages = [$"# Results\n\n{body}", $"# References\n\n{references}"];
        try
        {
            documentId = await creator.CreateProjectDocumentAsync(projectId);
            version = await WaitForPipelineAsync(await LatestVersionIdAsync(documentId));
        }
        finally
        {
            fixture.Ai.OcrPages = null;
        }

        Assert.Equal(EmbeddingStatus.Completed, version.EmbeddingStatus);
        Assert.StartsWith("# References", version.ExtractedText![version.PageStarts![1]..]);

        List<ProjectDocumentChunk> chunks = await ChunksAsync(documentId);
        Assert.Contains(chunks, c => c.ChunkText.Contains("Section: Results"));

        await Api.WaitUntilAsync(async () => (await MeiliChunksAsync(documentId)).Count == chunks.Count, "chunks in Meilisearch");
        List<ProjectDocumentChunkDocument> indexed = await MeiliChunksAsync(documentId);
        Assert.Equal(chunks.Select(c => (c.StartChar, c.EndChar)), indexed.OrderBy(c => c.ChunkPart).Select(c => (c.StartChar, c.EndChar)));

        List<ProjectDocumentChunkDocument> withoutReferences = await MeiliChunksAsync(documentId, " AND isReference = false");
        Assert.Contains(withoutReferences, c => c.ChunkText.Contains("proposal 1 "));
        Assert.DoesNotContain(withoutReferences, c => c.ChunkPart == chunks[^1].ChunkPart);
    }

    [Fact]
    public async Task FailedReembed_KeepsTheTextItsChunksPointInto()
    {
        var (creator, _) = await fixture.LoginAsNewUserAsync();
        Guid projectId = await creator.CreateProjectAsync();
        string marker = Api.Unique("Second reading");
        Guid documentId, versionId;

        try
        {
            fixture.Ai.OcrPages = ["The first reading."];
            documentId = await creator.CreateProjectDocumentAsync(projectId);
            versionId = await LatestVersionIdAsync(documentId);
            await WaitForPipelineAsync(versionId);

            // As when a newer OCR model reads the file differently
            fixture.Ai.OcrPages = [marker];
            await fixture.Storage.DeleteObjectAsync(BucketName, $"{ProjectDocumentService.StorageKey(versionId)}-ocr");
            fixture.Ai.FailEmbeddingsContaining(marker);
            await RunPipelineAsync(versionId);
            ProjectDocumentVersion failed = (await VersionAsync(versionId))!;
            Assert.Equal(EmbeddingStatus.Failed, failed.EmbeddingStatus);
            Assert.Equal("The first reading.", failed.ExtractedText!.Trim());

            fixture.Ai.StopFailing(marker);
            await RunPipelineAsync(versionId);
        }
        finally
        {
            fixture.Ai.StopFailing(marker);
            fixture.Ai.OcrPages = null;
        }

        Assert.Equal(marker, (await VersionAsync(versionId))!.ExtractedText!.Trim());
        ProjectDocumentChunk chunk = Assert.Single(await ChunksAsync(documentId));
        Assert.Equal(marker.Length, chunk.EndChar);

        async Task RunPipelineAsync(Guid id)
        {
            using IServiceScope scope = fixture.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<IngestionService>().RunProjectDocumentPipelineAsync(id);
        }
    }

    [Fact]
    public async Task NewVersion_ReplacesThePreviousVersionsChunks()
    {
        var (creator, _) = await fixture.LoginAsNewUserAsync();
        Guid projectId = await creator.CreateProjectAsync();
        string oldMarker = Api.Unique("Draft one"), newMarker = Api.Unique("Draft two");
        Guid documentId = await creator.CreateProjectDocumentAsync(projectId, fileName: "plan.docx", content: TestDocuments.Docx(oldMarker));
        await WaitForPipelineAsync(await LatestVersionIdAsync(documentId));

        Guid secondVersion = await AddVersionAsync(creator, projectId, documentId, TestDocuments.Docx(newMarker));
        await WaitForPipelineAsync(secondVersion);

        List<ProjectDocumentChunk> chunks = await ChunksAsync(documentId);
        Assert.NotEmpty(chunks);
        Assert.All(chunks, c => Assert.Equal(secondVersion, c.VersionId));
        Assert.DoesNotContain(chunks, c => c.ChunkText.Contains(oldMarker));

        await Api.WaitUntilAsync(async () =>
        {
            var meili = await MeiliChunksAsync(documentId);
            return meili.Count == chunks.Count && meili.All(c => c.VersionId == secondVersion.ToString());
        }, "Meilisearch to hold only the second version's chunks");
    }

    [Fact]
    public async Task NewVersionWithoutText_RemovesThePreviousVersionsChunks()
    {
        var (creator, _) = await fixture.LoginAsNewUserAsync();
        Guid projectId = await creator.CreateProjectAsync();
        Guid documentId = await creator.CreateProjectDocumentAsync(projectId, fileName: "plan.docx", content: TestDocuments.Docx(Api.Unique("Has text")));
        await WaitForPipelineAsync(await LatestVersionIdAsync(documentId));
        await Api.WaitUntilAsync(async () => (await MeiliChunksAsync(documentId)).Count > 0, "chunks in Meilisearch");

        Guid emptyVersion = await AddVersionAsync(creator, projectId, documentId, TestDocuments.Docx());
        ProjectDocumentVersion version = await WaitForPipelineAsync(emptyVersion);

        Assert.Equal(EmbeddingStatus.Completed, version.EmbeddingStatus);
        Assert.Null(version.ExtractedText);
        Assert.Empty(await ChunksAsync(documentId));
        await Api.WaitUntilAsync(async () => (await MeiliChunksAsync(documentId)).Count == 0, "Meilisearch chunks to be removed");
    }

    [Fact]
    public async Task OlderVersionFinishingLast_DoesNotOverwriteTheNewerChunks()
    {
        var (creator, _) = await fixture.LoginAsNewUserAsync();
        Guid projectId = await creator.CreateProjectAsync();
        string oldMarker = Api.Unique("Old text"), newMarker = Api.Unique("New text");
        Guid documentId = await creator.CreateProjectDocumentAsync(projectId, fileName: "plan.docx", content: TestDocuments.Docx(oldMarker));
        Guid firstVersion = await LatestVersionIdAsync(documentId);
        await WaitForPipelineAsync(firstVersion);
        Guid secondVersion = await AddVersionAsync(creator, projectId, documentId, TestDocuments.Docx(newMarker));
        await WaitForPipelineAsync(secondVersion);

        using IServiceScope scope = fixture.Services.CreateScope();

        // The swap itself refuses a version that is no longer the latest: the check that closes the race
        bool replaced = await scope.ServiceProvider.GetRequiredService<IVectorStore>()
            .ReplaceProjectDocumentPointsAsync(documentId, firstVersion, [new(oldMarker, ChunkType.ContentText, 0)], oldMarker, null);
        Assert.False(replaced);

        // And the whole pipeline for the old version, as when it waited in the queue behind the new one
        await scope.ServiceProvider.GetRequiredService<IngestionService>().RunProjectDocumentPipelineAsync(firstVersion);

        Assert.Equal(EmbeddingStatus.Completed, (await VersionAsync(firstVersion))!.EmbeddingStatus);
        List<ProjectDocumentChunk> chunks = await ChunksAsync(documentId);
        Assert.NotEmpty(chunks);
        Assert.All(chunks, c => Assert.Equal(secondVersion, c.VersionId));
        Assert.Contains(chunks, c => c.ChunkText.Contains(newMarker));
    }

    [Fact]
    public async Task ReplacingChunksOfADeletedDocument_ChangesNothing()
    {
        using IServiceScope scope = fixture.Services.CreateScope();

        bool replaced = await scope.ServiceProvider.GetRequiredService<IVectorStore>()
            .ReplaceProjectDocumentPointsAsync(Guid.NewGuid(), Guid.NewGuid(), [new("orphan", ChunkType.ContentText, 0)], "orphan", null);

        Assert.False(replaced);
    }

    [Fact]
    public async Task FailedConversion_LeavesTheDocumentSearchable()
    {
        var (creator, _) = await fixture.LoginAsNewUserAsync();
        Guid projectId = await creator.CreateProjectAsync();
        Guid documentId;
        ProjectDocumentVersion version;

        fixture.Ai.FailConversions = true;
        try
        {
            documentId = await creator.CreateProjectDocumentAsync(projectId, fileName: "plan.docx", content: TestDocuments.Docx(Api.Unique("Searchable anyway")));
            version = await WaitForPipelineAsync(await LatestVersionIdAsync(documentId));
        }
        finally
        {
            fixture.Ai.FailConversions = false;
        }

        Assert.Equal(EmbeddingStatus.Failed, version.PreviewStatus);
        Assert.Equal(EmbeddingStatus.Completed, version.EmbeddingStatus);
        Assert.NotEmpty(await ChunksAsync(documentId));
        Assert.False(fixture.Storage.Exists(BucketName, ProjectDocumentService.PreviewKey(version.Id)));

        HttpResponseMessage preview = await creator.GetAsync($"/project-documents/{documentId}/versions/{version.Id}/preview");
        await Api.EnsureAsync(preview, HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task OpenDocumentText_GetsAPreview_AndSearchableChunks()
    {
        var (creator, _) = await fixture.LoginAsNewUserAsync();
        Guid projectId = await creator.CreateProjectAsync();
        string marker = Api.Unique("Written in LibreOffice");
        byte[] odt = TestDocuments.Odt($"<text:h>Plan</text:h><text:p>{marker}</text:p>");

        Guid documentId = await creator.CreateProjectDocumentAsync(projectId, fileName: "plan.odt", content: odt);
        ProjectDocumentVersion version = await WaitForPipelineAsync(await LatestVersionIdAsync(documentId));

        Assert.Equal("odt", version.Extension);
        Assert.Equal(EmbeddingStatus.Completed, version.PreviewStatus);
        Assert.Equal(EmbeddingStatus.Completed, version.EmbeddingStatus);
        Assert.Contains(marker, version.ExtractedText);
        Assert.Contains(await ChunksAsync(documentId), c => c.ChunkText.Contains(marker));
        Assert.Equal(FakeAiServer.ConvertedPdf, await creator.GetByteArrayAsync($"/project-documents/{documentId}/versions/{version.Id}/preview"));

        HttpResponseMessage download = await creator.GetAsync($"/project-documents/{documentId}/versions/{version.Id}/download");
        await Api.EnsureAsync(download, HttpStatusCode.OK);
        Assert.Equal("application/vnd.oasis.opendocument.text", download.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Pdf_IsItsOwnPreview()
    {
        var (creator, _) = await fixture.LoginAsNewUserAsync();
        Guid projectId = await creator.CreateProjectAsync();
        byte[] pdf = "%PDF-1.4 its own preview"u8.ToArray();
        Guid documentId = await creator.CreateProjectDocumentAsync(projectId, content: pdf);

        // Embedding fails here (no OCR fake), which must not affect the preview
        ProjectDocumentVersion version = await WaitForPipelineAsync(await LatestVersionIdAsync(documentId));

        Assert.Equal(EmbeddingStatus.Completed, version.PreviewStatus);
        Assert.Equal(pdf.Length, version.SizeBytes);
        Assert.False(fixture.Storage.Exists(BucketName, ProjectDocumentService.PreviewKey(version.Id)));
        Assert.Equal(pdf, await creator.GetByteArrayAsync($"/project-documents/{documentId}/versions/{version.Id}/preview"));
    }

    [Fact]
    public async Task DeletingADocument_RemovesItsChunksAndFiles()
    {
        var (creator, _) = await fixture.LoginAsNewUserAsync();
        Guid projectId = await creator.CreateProjectAsync();
        Guid documentId = await creator.CreateProjectDocumentAsync(projectId, fileName: "plan.docx", content: TestDocuments.Docx(Api.Unique("To be deleted")));
        Guid versionId = await LatestVersionIdAsync(documentId);
        await WaitForPipelineAsync(versionId);
        await Api.WaitUntilAsync(async () => (await MeiliChunksAsync(documentId)).Count > 0, "chunks in Meilisearch");
        Assert.True(fixture.Storage.Exists(BucketName, ProjectDocumentService.PreviewKey(versionId)));

        await Api.EnsureAsync(await creator.DeleteAsync($"/project-documents/{documentId}"), HttpStatusCode.NoContent);

        Assert.Empty(await ChunksAsync(documentId));
        Assert.False(fixture.Storage.Exists(BucketName, ProjectDocumentService.StorageKey(versionId)));
        Assert.False(fixture.Storage.Exists(BucketName, ProjectDocumentService.PreviewKey(versionId)));
        await Api.WaitUntilAsync(async () => (await MeiliChunksAsync(documentId)).Count == 0, "Meilisearch chunks to be removed");
    }

    [Fact]
    public async Task DeletingTheProject_RemovesItsDocumentsAndChunks()
    {
        var (creator, _) = await fixture.LoginAsNewUserAsync();
        Guid projectId = await creator.CreateProjectAsync();
        Guid documentId = await creator.CreateProjectDocumentAsync(projectId, fileName: "plan.docx", content: TestDocuments.Docx(Api.Unique("Project goes away")));
        await WaitForPipelineAsync(await LatestVersionIdAsync(documentId));
        await Api.WaitUntilAsync(async () => (await MeiliChunksAsync(documentId)).Count > 0, "chunks in Meilisearch");

        await Api.EnsureAsync(await creator.DeleteAsync($"/projects/{projectId}"), HttpStatusCode.NoContent);

        using (IServiceScope scope = fixture.Services.CreateScope())
            Assert.False(await scope.ServiceProvider.GetRequiredService<DatabaseContext>().ProjectDocuments.AnyAsync(d => d.Id == documentId));
        Assert.Empty(await ChunksAsync(documentId));
        await Api.WaitUntilAsync(async () => (await MeiliChunksAsync(documentId)).Count == 0, "Meilisearch chunks to be removed");
    }

    // Retries and admin actions

    [Fact]
    public async Task PreviewRetry_CountsFailures_AndOnSuccessLeavesTheChunksAlone()
    {
        var (creator, _) = await fixture.LoginAsNewUserAsync();
        Guid projectId = await creator.CreateProjectAsync();
        Guid documentId, versionId;
        using IServiceScope scope = fixture.Services.CreateScope();
        IngestionService ingestion = scope.ServiceProvider.GetRequiredService<IngestionService>();

        fixture.Ai.FailConversions = true;
        try
        {
            documentId = await creator.CreateProjectDocumentAsync(projectId, fileName: "plan.docx", content: TestDocuments.Docx(Api.Unique("Retry me")));
            versionId = await LatestVersionIdAsync(documentId);
            ProjectDocumentVersion failed = await WaitForPipelineAsync(versionId);
            Assert.Equal((EmbeddingStatus.Failed, 1), (failed.PreviewStatus, failed.PreviewFailures));
            Assert.NotNull(failed.PreviewLastAttempt);

            await ingestion.RunProjectDocumentPipelineAsync(versionId, preview: true, embedding: false);
            Assert.Equal(2, (await VersionAsync(versionId))!.PreviewFailures);
        }
        finally
        {
            fixture.Ai.FailConversions = false;
        }

        Guid[] chunksBefore = [.. (await ChunksAsync(documentId)).Select(c => c.Id)];

        await ingestion.RunProjectDocumentPipelineAsync(versionId, preview: true, embedding: false);

        ProjectDocumentVersion version = (await VersionAsync(versionId))!;
        Assert.Equal((EmbeddingStatus.Completed, 0), (version.PreviewStatus, version.PreviewFailures));
        Assert.True(fixture.Storage.Exists(BucketName, ProjectDocumentService.PreviewKey(versionId)));

        // Re-embedding would have swapped in new chunk rows; a preview-only retry must not touch them
        Assert.Equal(EmbeddingStatus.Completed, version.EmbeddingStatus);
        Assert.Equal(chunksBefore, (await ChunksAsync(documentId)).Select(c => c.Id));
    }

    [Fact]
    public async Task PdfPreview_DoesNotNeedGotenberg()
    {
        var (creator, _) = await fixture.LoginAsNewUserAsync();
        Guid projectId = await creator.CreateProjectAsync();

        fixture.Ai.FailConversions = true;
        try
        {
            Guid documentId = await creator.CreateProjectDocumentAsync(projectId);
            ProjectDocumentVersion version = await WaitForPipelineAsync(await LatestVersionIdAsync(documentId));

            Assert.Equal((EmbeddingStatus.Completed, 0), (version.PreviewStatus, version.PreviewFailures));
        }
        finally
        {
            fixture.Ai.FailConversions = false;
        }
    }

    [Fact]
    public async Task ReindexSearch_RebuildsProjectDocumentChunks_AndDropsStaleOnes()
    {
        var (creator, _) = await fixture.LoginAsNewUserAsync();
        Guid projectId = await creator.CreateProjectAsync();
        Guid documentId = await creator.CreateProjectDocumentAsync(projectId, fileName: "plan.docx", content: TestDocuments.Docx(Api.Unique("Kept by reindex")));
        await WaitForPipelineAsync(await LatestVersionIdAsync(documentId));
        int chunkCount = (await ChunksAsync(documentId)).Count;

        // A chunk of a document that no longer exists, as left behind when a delete never reached Meilisearch
        Guid staleDocumentId = Guid.NewGuid();
        await fixture.Services.CreateScope().ServiceProvider.GetRequiredService<ProjectDocumentChunkSearchIndexService>().IndexChunksAsync([new()
        {
            Id = Guid.NewGuid().ToString(),
            DocumentId = staleDocumentId.ToString(),
            ProjectId = projectId.ToString(),
            VersionId = Guid.NewGuid().ToString(),
            ChunkPart = 0,
            ChunkText = "stale",
            Vectors = new() { ["default"] = FakeAiServer.VectorFor("stale") }
        }]);
        await Api.WaitUntilAsync(async () => (await MeiliChunksAsync(staleDocumentId)).Count == 1, "the stale chunk in Meilisearch");

        HttpClient owner = await fixture.LoginAsAdminAsync();
        await Api.EnsureAsync(await owner.PostAsync("/admin/reindex-search", null), HttpStatusCode.Accepted);

        await Api.WaitUntilAsync(async () =>
            (await MeiliChunksAsync(staleDocumentId)).Count == 0 && (await MeiliChunksAsync(documentId)).Count == chunkCount,
            "reindex to drop the stale chunk and keep the real ones", timeoutSeconds: 60);
        Assert.All(await MeiliChunksAsync(documentId), c => Assert.NotNull(c.EndChar));
    }

    [Fact]
    public async Task ReEmbed_RedoesTheLatestVersion_AndRevivesPreviewsTheRetriesGaveUpOn()
    {
        var (creator, _) = await fixture.LoginAsNewUserAsync();
        Guid projectId = await creator.CreateProjectAsync();

        Guid embeddedDocument = await creator.CreateProjectDocumentAsync(projectId, fileName: "plan.docx", content: TestDocuments.Docx(Api.Unique("Re-embed me")));
        Guid embeddedVersion = await LatestVersionIdAsync(embeddedDocument);
        await WaitForPipelineAsync(embeddedVersion);
        Guid[] chunksBefore = [.. (await ChunksAsync(embeddedDocument)).Select(c => c.Id)];

        Guid previewDocument, previewVersion;
        fixture.Ai.FailConversions = true;
        try
        {
            previewDocument = await creator.CreateProjectDocumentAsync(projectId, fileName: "plan.docx", content: TestDocuments.Docx(Api.Unique("No preview")));
            previewVersion = await LatestVersionIdAsync(previewDocument);
            await WaitForPipelineAsync(previewVersion);
        }
        finally
        {
            fixture.Ai.FailConversions = false;
        }

        using (IServiceScope scope = fixture.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<DatabaseContext>().ProjectDocumentVersions
                .Where(v => v.Id == previewVersion)
                .ExecuteUpdateAsync(s => s.SetProperty(v => v.PreviewFailures, Services.Background.EmbeddingRetryService.MaxFailures));

        HttpClient owner = await fixture.LoginAsAdminAsync();
        await Api.EnsureAsync(await owner.PostAsync("/admin/reembed?includeResources=false&includeEntities=false", null), HttpStatusCode.Accepted);
        await Api.WaitUntilAsync(async () =>
            !(await owner.GetFromJsonAsync<System.Text.Json.JsonElement>("/admin/reembed/status")).GetProperty("isRunning").GetBoolean(),
            "the re-embed run to finish", timeoutSeconds: 60);

        List<ProjectDocumentChunk> chunksAfter = await ChunksAsync(embeddedDocument);
        Assert.NotEmpty(chunksAfter);
        Assert.Empty(chunksAfter.Select(c => c.Id).Intersect(chunksBefore));
        Assert.All(chunksAfter, c => Assert.Equal(embeddedVersion, c.VersionId));
        Assert.Equal(EmbeddingStatus.Completed, (await VersionAsync(embeddedVersion))!.EmbeddingStatus);

        ProjectDocumentVersion revived = (await VersionAsync(previewVersion))!;
        Assert.Equal((EmbeddingStatus.Completed, 0), (revived.PreviewStatus, revived.PreviewFailures));
        Assert.True(fixture.Storage.Exists(BucketName, ProjectDocumentService.PreviewKey(previewVersion)));
    }

    #region Helpers

    /// <summary>A minimal valid Word document with one paragraph per string.</summary>
    private static async Task<Guid> AddVersionAsync(HttpClient client, Guid projectId, Guid documentId, byte[] docx)
    {
        string upload = await client.UploadProjectDocumentFileAsync("plan.docx", docx);
        return await Api.ReadGuidAsync(await client.PostAsJsonAsync($"/project-documents/{documentId}/versions",
            new { objectName = upload, fileName = "plan.docx" }));
    }

    private async Task<Guid> LatestVersionIdAsync(Guid documentId)
    {
        using IServiceScope scope = fixture.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<DatabaseContext>().ProjectDocumentVersions
            .Where(v => v.DocumentId == documentId)
            .OrderByDescending(v => v.VersionNumber)
            .Select(v => v.Id)
            .FirstAsync();
    }

    private async Task<ProjectDocumentVersion?> VersionAsync(Guid versionId)
    {
        using IServiceScope scope = fixture.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<DatabaseContext>().ProjectDocumentVersions
            .AsNoTracking()
            .FirstOrDefaultAsync(v => v.Id == versionId);
    }

    /// <summary>Waits until both the preview and the embedding of a version have finished, either way.</summary>
    private async Task<ProjectDocumentVersion> WaitForPipelineAsync(Guid versionId)
    {
        static bool Done(EmbeddingStatus status) => status is EmbeddingStatus.Completed or EmbeddingStatus.Failed;

        ProjectDocumentVersion? version = null;
        await Api.WaitUntilAsync(async () =>
        {
            version = await VersionAsync(versionId);
            return version != null && Done(version.PreviewStatus) && Done(version.EmbeddingStatus);
        }, $"pipeline of project document version {versionId}");
        return version!;
    }

    private async Task<List<ProjectDocumentChunk>> ChunksAsync(Guid documentId)
    {
        using IServiceScope scope = fixture.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<DatabaseContext>().ProjectDocumentChunks
            .AsNoTracking()
            .Where(c => c.DocumentId == documentId)
            .OrderBy(c => c.ChunkPart)
            .ToListAsync();
    }

    private async Task<List<ProjectDocumentChunkDocument>> MeiliChunksAsync(Guid documentId, string filter = "")
    {
        MeilisearchClient meili = fixture.Services.GetRequiredService<MeilisearchClient>();
        var result = await meili.Index("project-doc-chunks").GetDocumentsAsync<ProjectDocumentChunkDocument>(new DocumentsQuery
        {
            Filter = $"documentId = \"{documentId}\"{filter}",
            Fields = ["id", "documentId", "projectId", "versionId", "chunkPart", "chunkText", "startChar", "endChar"]
        });
        return [.. result.Results];
    }

    #endregion
}
