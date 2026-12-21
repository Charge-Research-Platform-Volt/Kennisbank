namespace KnowledgeBank.Models;

/// <summary>How a person or organisation is linked to a resource: it wrote it, helped produce it, or it's what the resource is about</summary>
public enum LinkKind { Author, Production, Subject }

/// <summary>One link between a resource and a person or organisation. Role is the relation's own role text, if it has one</summary>
public record ResourceLink(Guid ResourceId, Guid ItemId, string ItemName, string ItemType, LinkKind Kind, string? Role = null);

public record PersonProfile(string? Occupation, string[] Organisations);
public record OrganisationMember(Guid Id, string Name, string? Role);