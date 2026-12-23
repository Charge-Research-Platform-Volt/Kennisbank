using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json.Serialization;

namespace KnowledgeBank.Models;

[Table("message-attachments")]
public class MessageAttachments
{
    [Column("id")]
    [Key]
    public required Guid Id { get; set; }

    [Column("chat-id")]
    public required Guid ChatId { get; set; }

    [Column("message-id")]
    public Guid? MessageId { get; set; }

    [Column("file-name")]
    public required string FileName { get; set; }

    [Column("extension")]
    public required string Extension { get; set; }

    /// <summary>
    /// The file's full text. Kept for every attachment after the update. Attachments chunked before
    /// that only have their search chunks, so theirs is null
    /// </summary>
    [Column("extracted-text")]
    public string? ExtractedText { get; set; }

    /// <summary>
    /// Where each page starts in ExtractedText: page n starts at PageStarts[n - 1].
    /// Null when the file has no pages (docx, plain text) or was attached before pages were kept
    /// </summary>
    [Column("page-starts")]
    public int[]? PageStarts { get; set; }

    /// <summary>
    /// Too large to include whole: searched and read in pieces instead
    /// </summary>
    [Column("is-chunked")]
    public required bool IsChunked { get; set; }

    [Column("description")]
    public string? Description { get; set; }

    [Column("created-on")]
    public required DateTime CreatedOn { get; set; }

    [Column("detached")]
    public bool Detached { get; set; } = false;

    // Navigation properties
    [JsonIgnore] public virtual Chats Chat { get; set; } = null!;
    [JsonIgnore] public virtual Messages? Message { get; set; }
}

public class MessageAttachmentCreateDto
{
    public required string ObjectName { get; set; }
    public required string FileName { get; set; }
}