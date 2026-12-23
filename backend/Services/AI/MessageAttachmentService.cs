using KnowledgeBank.Data;
using KnowledgeBank.Models;
using KnowledgeBank.Services.Search;
using KnowledgeBank.Services.Storage;
using KnowledgeBank.Utils;
using Microsoft.EntityFrameworkCore;

namespace KnowledgeBank.Services.AI;

public class MessageAttachmentService(DatabaseContext db, IStorageService storageService, TextExtractionService textExtractionService, EmbeddingService embeddingService, AttachmentChunkSearchIndexService attachmentChunkSearchIndexService, EnvironmentConfig environmentConfig)
{
    // Attachments up to this size go into the conversation whole; larger ones are searched and read in pieces.
    // ~90k characters, about 30-40 pages. TODO: Calibrate
    internal const int MaxInlineAttachmentTokens = 30_000;

    private readonly string bucketName = environmentConfig.GetVariableValue(EnvironmentVariable.S3_BUCKET_NAME);
    private static int EstimateTokens(string text) => Math.Max(1, text.Length / 3);

    public async Task<MessageAttachments> CreatePendingAttachmentAsync(Guid chatId, Guid objectId, string fileName)
    {
        string extension = Path.GetExtension(fileName);

        ObjectDownloadResponse response = await storageService.DownloadObjectAsync(bucketName, objectId.ToString());
        await using var stream = response.Stream;

        // The same extraction as library files, so PDFs and slides keep where each page starts
        OcrResult extracted = await textExtractionService.ExtractOcrResultFromFileAsync(stream, extension);
        bool isChunked = EstimateTokens(extracted.Text) > MaxInlineAttachmentTokens;

        MessageAttachments attachment = new()
        {
            Id = objectId,
            ChatId = chatId,
            MessageId = null,
            FileName = fileName,
            Extension = extension,
            ExtractedText = extracted.Text,
            PageStarts = extracted.PageStarts,
            IsChunked = isChunked,
            CreatedOn = DateTime.UtcNow
        };

        await db.MessageAttachments.AddAsync(attachment);
        await db.SaveChangesAsync();

        if (isChunked)
            await IndexAttachmentChunksAsync(attachment, extracted.Text);

        return attachment;
    }

    public async Task<bool> DetachAttachmentAsync(Guid chatId, Guid attachmentId)
    {
        MessageAttachments? attachment = await db.MessageAttachments.FirstOrDefaultAsync(a => a.Id == attachmentId && a.ChatId == chatId);
        if (attachment == null) return false;

        attachment.Detached = true;
        await db.SaveChangesAsync();

        return true;
    }

    private async Task IndexAttachmentChunksAsync(MessageAttachments attachment, string extractedText)
    {
        List<string> chunks = IngestionService.SplitTextIntoChunks(extractedText, markdownSplit: true);
        if (chunks.Count == 0) return;

        float[][] embeddings = await embeddingService.GenerateEmbeddings(chunks);

        var documents = chunks.Select((chunkText, i) => new AttachmentChunkDocument
        {
            Id = $"{attachment.Id}-{i}",
            AttachmentId = attachment.Id.ToString(),
            ChatId = attachment.ChatId.ToString(),
            ChunkPart = i,
            ChunkText = chunkText,
            Vectors = new Dictionary<string, float[]> { ["default"] = embeddings[i] }
        }).ToList();

        await attachmentChunkSearchIndexService.IndexChunksAsync(documents);
    }
}