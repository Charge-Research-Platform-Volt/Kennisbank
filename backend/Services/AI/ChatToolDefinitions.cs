namespace KnowledgeBank.Services.AI;

public static class ChatToolDefinitions
{
    public static readonly MistralFunction Search = new(
        "search_library",
        "Search the library for resources, people, or organisations. Returns the most relevant passages of each hit, verbatim. In a project chat with library search switched on, the results come in two sections: this project's items, then a few matches elsewhere in the library that aren't in the project.",
        new
        {
            type = "object",
            properties = new
            {
                query = new { type = "string", description = "Search query" },
                type = new { type = "string", @enum = new[] { "resource", "person", "organisation" }, description = "Filter by item type. Omit to search all." },
                limit = new { type = "integer", description = "Number of results to return (default 15, max 30)" }
            },
            required = new[] { "query" },
            additionalProperties = false
        }
    );

    public static readonly MistralFunction GetItemDetails = new(
        "get_item_details",
        "Get the full record of one library item by ID. For a resource: type, publication date, journal, publication code, language, source URL, description, abstract, a note from the team, authors, organisations and persons with their role, regions and tags. For a person: aliases, occupation, description, contact details and organisations. For an organisation: aliases, website, description and members.",
        new
        {
            type = "object",
            properties = new
            {
                id = new { type = "string", description = "Item UUID" },
                type = new { type = "string", @enum = new[] { "resource", "person", "organisation" }, description = "Item type" }
            },
            required = new[] { "id", "type" },
            additionalProperties = false
        }
    );

    public static readonly MistralFunction FindRelatedItems = new(
        "find_related_items",
        "List everything linked to one library item, grouped by kind. For a person or organisation: the resources it authored, other resources it's linked to, and related persons, organisations or members. For a resource: its authors, organisations and persons. Roles in brackets: \"production\" means it helped produce the resource (e.g. publisher, funder, commissioner, contributor), \"subject\" means the resource is about it or discusses it. Other bracketed text describes the relationship as recorded in the library.",
        new
        {
            type = "object",
            properties = new
            {
                id = new { type = "string", description = "Item UUID" },
                type = new { type = "string", @enum = new[] { "resource", "person", "organisation" }, description = "Item type" }
            },
            required = new[] { "id", "type" },
            additionalProperties = false
        }
    );

    public static readonly MistralFunction FindExperts = new(
        "find_experts",
        "Find the people and organisations behind a topic: who wrote about it, helped produce work on it, or has a profile that matches it. For questions like \"who could we invite for a podcast or panel on X?\", \"who are the experts on X?\" or \"which organisations work on X?\". It searches resources on the topic and ranks the people linked to them by how relevant and how recent their work is, with the reasons for each and their top resources. Persons who are only the subject of relevant resources are listed separately: check in the text how they appear before suggesting them as experts. Organisations are listed as a starting point for contact, with the people the library links to them.",
        new
        {
            type = "object",
            properties = new
            {
                topic = new { type = "string", description = "The topic in a few words, e.g. \"heat networks in social housing\"" }
            },
            required = new[] { "topic" },
            additionalProperties = false
        }
    );

    public static readonly MistralFunction SearchItemContent = new(
        "search_item_content",
        "Search within one library resource's full text and return up to 8 relevant passages, verbatim. Use this after search_library or get_item_details has identified a relevant resource and you need more of it than the search result showed, or to read a hit listed under \"More matches\". Persons and organisations have no text to search; use get_item_details for those.",
        new
        {
            type = "object",
            properties = new
            {
                id = new { type = "string", description = "Resource UUID" },
                query = new { type = "string", description = "What to search for within the resource's text" }
            },
            required = new[] { "id", "query" },
            additionalProperties = false
        }
    );

    public static readonly MistralFunction ReadLibraryItem = new(
        "read_library_item",
        "Read a library resource's full text in pieces. Use it when the question is about a document as a whole (a summary, its structure, every recommendation in it) or when search passages aren't enough; search first to find where to look. Documents with pages (PDFs, slides) are read by pages, e.g. \"12-20\", at most 20 pages per call; others by lines with offset and limit. Each call returns at most ~25k tokens and says where to continue. The first call on a long document without pages or offset starts with an outline of its headings and where they are.",
        new
        {
            type = "object",
            properties = new
            {
                id = new { type = "string", description = "Resource UUID" },
                pages = new { type = "string", description = "Page or page range to read, e.g. \"12\" or \"12-20\". Only for documents with pages." },
                offset = new { type = "integer", description = "Line to start at (1-based). Works for every document." },
                limit = new { type = "integer", description = "Most lines to read." }
            },
            required = new[] { "id" },
            additionalProperties = false
        }
    );

    public static readonly MistralFunction BrowseLibrary = new(
        "browse_library",
        "Browse resources using structured filters — regions, resource types, journals, publication date range — instead of semantic text search. Use this when the user asks for items matching specific facets (e.g. \"reports from 2024\", \"what do we have from the Netherlands?\") rather than a topical question. Facet values are names, not IDs — they are resolved automatically; unresolved names are reported back; list_facets shows which values exist. Results are newest first. Only matches resources, not people or organisations. In a project chat with library search switched on, the results come in two sections, like search_library.",
        new
        {
            type = "object",
            properties = new
            {
                regionNames = new { type = "array", items = new { type = "string" }, description = "Filter by region names" },
                resourceTypeNames = new { type = "array", items = new { type = "string" }, description = "Filter by resource type names" },
                journalNames = new { type = "array", items = new { type = "string" }, description = "Filter by journal names" },
                pubdateMin = new { type = "string", description = "Earliest publication date, e.g. 2024-01-01" },
                pubdateMax = new { type = "string", description = "Latest publication date, e.g. 2024-12-31" },
                limit = new { type = "integer", description = "Number of results to return (default 20, max 50)" }
            },
            additionalProperties = false
        }
    );

    public static readonly MistralFunction ListFacets = new(
        "list_facets",
        "List the regions, journals or resource types in the library, with how many resources have each. Use it for questions about what the library covers (e.g. \"which countries do we have the most on?\", \"which journals do we have?\", \"what kinds of resources are there?\") and to check a value's exact name before browse_library. Without query: the most-used values. With query: the values whose name matches, also those no resource has yet. In a project chat with library search off, it only counts this project's resources; with it on, it gives both counts.",
        new
        {
            type = "object",
            properties = new
            {
                facet = new { type = "string", @enum = new[] { "region", "journal", "resourceType" }, description = "Which values to list" },
                query = new { type = "string", description = "Part of a name to look for, e.g. \"nether\". Omit to list the most-used values" }
            },
            required = new[] { "facet" },
            additionalProperties = false
        }
    );

    public static readonly MistralFunction FindSimilarResources = new(
        "find_similar_resources",
        "Find resources similar in content to a given resource, based on vector similarity of their full text — not the same as find_related_items, which uses explicit tags/authors/organisations. Use this for \"more like this\" requests.",
        new
        {
            type = "object",
            properties = new
            {
                id = new { type = "string", description = "Resource UUID to find similar resources for" },
                limit = new { type = "integer", description = "Number of results to return (default 10, max 20)" }
            },
            required = new[] { "id" },
            additionalProperties = false
        }
    );

    public static readonly MistralFunction SearchAttachmentContent = new (
        "search_attachment_content",
        "Search within a large file attached to this chat and return its most relevant passages, verbatim, each with its pages or lines and section. The list of attached files, with their ids, is always provided as a system message. Small files are already in the conversation whole and don't need searching. Use read_attachment to read on from a passage or to read the file as a whole.",
        new
        {
            type = "object",
            properties = new
            {
                attachmentId = new { type = "string", description = "The attachment's ID" },
                query = new { type = "string", description = "What to search for within the file" }
            },
            required = new[] { "attachmentId", "query" },
            additionalProperties = false
        }
    );

    public static readonly MistralFunction ReadAttachment = new(
        "read_attachment",
        "Read a file attached to this chat in pieces. Use it for large files, and for files marked as not included in the conversation. Documents with pages (PDFs, slides) are read by pages, e.g. \"12-20\", at most 20 pages per call; others by lines with offset and limit. Each call returns at most ~25k tokens and says where to continue. The first call on a long file without pages or offset starts with an outline of its headings.",
        new
        {
            type = "object",
            properties = new
            {
                attachmentId = new { type = "string", description = "The attachment's ID" },
                pages = new { type = "string", description = "Page or page range to read, e.g. \"12\" or \"12-20\". Only for documents with pages" },
                offset = new { type = "integer", description = "Line to start at (1-based). Works for every document" },
                limit = new { type = "integer", description = "Most lines to read" }
            },
            required = new[] { "attachmentId" },
            additionalProperties = false
        }
    );

    public static readonly MistralFunction ListProjectDocuments = new(
        "list_project_documents",
        "List this project's own documents (project plans, minutes, draft reports, evaluations, ...) that the user can open: title, type, folder, latest version and who uploaded it when. These are separate from library items. Use this for questions about which documents exist or which is most recent, e.g. \"what were the latest minutes?\".",
        new { type = "object", properties = new { }, additionalProperties = false }
    );

    public static readonly MistralFunction SearchProjectDocuments = new(
        "search_project_documents",
        "Search the content of this project's own documents. Returns the best matching documents, each with its most relevant passages, quoted verbatim with their page or lines. Narrow the search to one document to get more passages from it.",
        new
        {
            type = "object",
            properties = new
            {
                query = new { type = "string", description = "What to search for" },
                documentId = new { type = "string", description = "Only search this document (its UUID). Omit to search all of them." }
            },
            required = new[] { "query" },
            additionalProperties = false
        }
    );

    public static readonly MistralFunction ReadProjectDocument = new(
        "read_project_document",
        "Read the latest version of one of this project's documents. Documents with pages (PDFs, slides) are read by pages, e.g. \"12-20\", at most 20 pages per call; others by lines with offset and limit. Each call returns at most ~25k tokens and says where to continue. The first call on a long document without pages or offset starts with an outline of its headings. Use search_project_documents first when you only need specific information.",
        new
        {
            type = "object",
            properties = new
            {
                documentId = new { type = "string", description = "The document's UUID" },
                pages = new { type = "string", description = "Page or page range to read, e.g. \"12\" or \"12-20\". Only for documents with pages." },
                offset = new { type = "integer", description = "Line to start at (1-based). Works for every document." },
                limit = new { type = "integer", description = "Most lines to read" }
            },
            required = new[] { "documentId" },
            additionalProperties = false
        }
    );

    public static readonly MistralFunction[] Library = [Search, GetItemDetails, FindRelatedItems, FindExperts, SearchItemContent, ReadLibraryItem, BrowseLibrary, ListFacets, FindSimilarResources, SearchAttachmentContent, ReadAttachment];
    public static readonly MistralFunction[] ProjectDocuments = [ListProjectDocuments, SearchProjectDocuments, ReadProjectDocument];
    public static readonly MistralFunction[] All = [.. Library, .. ProjectDocuments];

    /// <summary>The project document tools only exist in project chats: a library chat has no project to scope them to</summary>
    public static MistralFunction[] ForScope(bool inProject) => inProject ? All : Library;
}