namespace KnowledgeBank.Models.Chat;

/// <summary>A library item outside the project that matches a project chat's search, offered while library search is off</summary>
public record LibraryHintItem(Guid Id, string Name, string Type);