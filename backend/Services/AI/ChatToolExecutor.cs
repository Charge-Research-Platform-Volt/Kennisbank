using System.Diagnostics;
using System.Text;
using System.Text.Json;
using KnowledgeBank.Hubs;
using KnowledgeBank.Services.Background;
using KnowledgeBank.Models;
using KnowledgeBank.Services.Domain;
using KnowledgeBank.Services.Search;
using Microsoft.AspNetCore.SignalR;
using KnowledgeBank.Models.Chat;
using KnowledgeBank.Models.ProjectDocuments;

namespace KnowledgeBank.Services.AI;

public class ChatToolExecutor(EmbeddingService embeddingService, AttachmentChunkSearchIndexService attachmentChunkSearchIndexService, IServiceScopeFactory scopeFactory, IHubContext<AppHub, IAppHubClient> hubContext, UsageMetrics usageMetrics)
{
    private const float RelevanceThreshold = 0.25f;

    // Upper bound for one search result in the model's context. Tokens are estimated at ~3 characters each,
    // which overestimates, so the real size stays below this
    private const int SearchResultTokenBudget = 20_000;
    private static int EstimateTokens(string text) => Math.Max(1, text.Length / 3);

    private readonly Serilog.ILogger logger = Serilog.Log.ForContext<ChatToolExecutor>();

    // With library search switched on, a project chat's search also looks outside the project, but keeps that part small
    private const int ElsewhereSearchLimit = 5;
    private const int ElsewhereTokenBudget = 5_000;
    private const int BrowseElsewhereLimit = 10;
    private const string LibraryOff = "library search is switched off for this chat";
    // With library search off, each project search tells the chat UI which library items outside the project match:
    // any relevant ones when the project had nothing, otherwise only ones about as relevant as the project's best hit
    private const int LibraryHintLimit = 3;
    private const float LibraryHintMargin = 0.05f;

    // search_project_documents: the best documents with a few passages each, or more passages when it's about one document
    private const int ProjectDocumentLimit = 8;
    private const int PassagesPerDocument = 3;
    private const int PassagesInOneDocument = 8;

    private const int FacetListLimit = 30;

    // find_experts: how many resources and profiles it searches, and how many of each it lists
    private const int ExpertResourceLimit = 30;
    private const int ExpertProfileLimit = 10;
    private const int ExpertPersonLimit = 15;
    private const int ExpertOrganisationLimit = 8;
    private const int ExpertSubjectLimit = 8;
    private const int ExpertTopWork = 3;
    private const int ExpertMembersShown = 4;

    /// <summary>
    /// Which resources a chat may reach. Outside a project chat: all of them. In a project chat with library search on:
    /// all of them too, but it says which are outside the project. With it off: only the project's own resources.
    /// Persons and organisations aren't listed, because a project's resources link them without them being added
    /// </summary>
    private sealed class ProjectScope(HashSet<Guid>? projectItems, bool includeLibrary)
    {
        public static readonly ProjectScope WholeLibrary = new(null, true);
        public bool Allows(Guid resourceId) => projectItems == null || includeLibrary || projectItems.Contains(resourceId);
        public bool IsOutside(Guid resourceId) => projectItems != null && !projectItems.Contains(resourceId);
        public string Label(Guid resourceId) => IsOutside(resourceId) ? " (not in this project)" : "";
    }

    private static async Task<ProjectScope> GetProjectScopeAsync(ProjectService projectService, ChatToolContext context)
        => context.ProjectId is Guid id
            ? new ProjectScope([.. await projectService.GetTreeItemIdsAsync(id)], context.IncludeLibrary)
            : ProjectScope.WholeLibrary;

    public async Task<string> ExecuteAsync(MistralToolCall toolCall, string userQuestion, ChatToolContext context, CancellationToken cancellationToken)
    {
        // Tool names come from the model, so unknown ones share one metric instead of each creating their own
        string metric = ChatToolDefinitions.All.Any(t => t.Name == toolCall.Name) ? $"chat.tool.{toolCall.Name}" : "chat.tool.unknown";
        Stopwatch stopwatch = Stopwatch.StartNew();

        try
        {
            using var args = JsonDocument.Parse(toolCall.Arguments);
            await using var scope = scopeFactory.CreateAsyncScope();

            string result = toolCall.Name switch
            {
                "search_library" => await HandleSearchAsync(
                    scope.ServiceProvider.GetRequiredService<LibraryService>(),
                    scope.ServiceProvider.GetRequiredService<ProjectService>(),
                    args, userQuestion, context, cancellationToken),
                "get_item_details" => await HandleGetItemDetailsAsync(
                    scope.ServiceProvider.GetRequiredService<ResourceService>(),
                    scope.ServiceProvider.GetRequiredService<PersonService>(),
                    scope.ServiceProvider.GetRequiredService<OrganisationService>(),
                    scope.ServiceProvider.GetRequiredService<ProjectService>(),
                    args, context, cancellationToken),
                "find_related_items" => await HandleFindRelatedItemsAsync(
                    scope.ServiceProvider.GetRequiredService<ResourceService>(),
                    scope.ServiceProvider.GetRequiredService<PersonService>(),
                    scope.ServiceProvider.GetRequiredService<OrganisationService>(),
                    scope.ServiceProvider.GetRequiredService<LibraryService>(),
                    scope.ServiceProvider.GetRequiredService<ProjectService>(),
                    args, context, cancellationToken),
                "find_experts" => await HandleFindExpertsAsync(
                    scope.ServiceProvider.GetRequiredService<LibraryService>(),
                    scope.ServiceProvider.GetRequiredService<ProjectService>(),
                    args, context, cancellationToken),
                "search_item_content" => await HandleSearchItemContentAsync(
                    scope.ServiceProvider.GetRequiredService<LibraryService>(),
                    scope.ServiceProvider.GetRequiredService<ProjectService>(),
                    args, context, cancellationToken),
                "read_library_item" => await HandleReadLibraryItemAsync(
                    scope.ServiceProvider.GetRequiredService<LibraryService>(),
                    scope.ServiceProvider.GetRequiredService<ProjectService>(),
                    args, context),
                "browse_library" => await HandleBrowseLibraryAsync(
                    scope.ServiceProvider.GetRequiredService<LibraryService>(),
                    scope.ServiceProvider.GetRequiredService<TaxonomySearchIndexService>(),
                    scope.ServiceProvider.GetRequiredService<ProjectService>(),
                    args, context, cancellationToken),
                "list_facets" => await HandleListFacetsAsync(
                    scope.ServiceProvider.GetRequiredService<LibraryService>(),
                    scope.ServiceProvider.GetRequiredService<TaxonomySearchIndexService>(),
                    scope.ServiceProvider.GetRequiredService<ProjectService>(),
                    args, context, cancellationToken),
                "find_similar_resources" => await HandleFindSimilarResourcesAsync(
                    scope.ServiceProvider.GetRequiredService<ChunkSearchIndexService>(),
                    scope.ServiceProvider.GetRequiredService<LibraryService>(),
                    scope.ServiceProvider.GetRequiredService<ProjectService>(),
                    args, context, cancellationToken),
                "search_attachment_content" => await HandleSearchAttachmentContentAsync(
                    scope.ServiceProvider.GetRequiredService<ChatService>(),
                    args, context, cancellationToken),
                "read_attachment" => await HandleReadAttachmentAsync(
                    scope.ServiceProvider.GetRequiredService<ChatService>(),
                    args, context),
                "list_project_documents" => await HandleListProjectDocumentsAsync(
                    scope.ServiceProvider.GetRequiredService<ProjectDocumentService>(),
                    scope.ServiceProvider.GetRequiredService<ProjectService>(),
                    context),
                "search_project_documents" => await HandleSearchProjectDocumentsAsync(
                    scope.ServiceProvider.GetRequiredService<ProjectDocumentService>(),
                    scope.ServiceProvider.GetRequiredService<ProjectDocumentChunkSearchIndexService>(),
                    args, context),
                "read_project_document" => await HandleReadProjectDocumentAsync(
                    scope.ServiceProvider.GetRequiredService<ProjectDocumentService>(),
                    args, context),
                _ => "Error: unknown tool"
            };

            usageMetrics.Record(metric, success: metric != "chat.tool.unknown", duration: stopwatch.Elapsed);
            return result;
        }
        catch (Exception ex)
        {
            usageMetrics.Record(metric, success: false, duration: stopwatch.Elapsed);
            logger.Error(ex, "Tool call failed for {ToolName} with args: {Args}", toolCall.Name, toolCall.Arguments);
            return $"Tool call failed: {ex.Message}";
        }
    }

    /// <summary>
    /// Formats search hits as verbatim passages, grouped per item under its citation line. Passages are added round-robin
    /// (every hit's best passage first, then every hit's second, ...) until the token budget is spent, so the budget
    /// buys breadth before depth. Hits that got no room are listed by id so the model can read them with search_item_content.
    /// </summary>
    internal static string FormatSearchResults(List<LibraryItemWithChunks> results, IReadOnlyDictionary<Guid, ResourceText>? texts = null, int tokenBudget = SearchResultTokenBudget)
    {
        List<LibraryItemWithChunks> relevant = [.. results.Where(i => i.Score >= RelevanceThreshold)];
        if (relevant.Count == 0)
            return "No relevant results found";

        List<string>[] passages = [.. relevant.Select(i => SourcePassages.Build(i.MatchedChunks, texts?.GetValueOrDefault(i.Item.Id)))];
        List<string>[] included = PickWithinBudget(passages, tokenBudget);

        StringBuilder sb = new();
        List<LibraryItemWithChunks> notShown = [];

        for (int i = 0; i < relevant.Count; i++)
        {
            LibraryItemWithChunks item = relevant[i];

            if (included[i].Count == 0 && passages[i].Count > 0)
            {
                notShown.Add(item);
                continue;
            }

            sb.AppendLine($"{item.Item.Name} ({item.Item.Type})");
            sb.AppendLine($"Cite as: [SRC:{item.Item.Id}]");
            sb.AppendLine($"Relevance: {item.Score:F2}");

            if (included[i].Count > 0)
            {
                sb.AppendLine("Passages:");
                sb.AppendLine(string.Join("\n---\n", included[i]));
            }
            else if (!string.IsNullOrWhiteSpace(item.Item.Description))
            {
                sb.AppendLine($"Description: {item.Item.Description}");
            }

            sb.AppendLine();
        }

        if (notShown.Count > 0)
        {
            // No citation marker on purpose: there's nothing shown yet to cite
            sb.AppendLine("More matches, not shown to keep this result small. Use search_item_content on one to read its relevant passages:");
            foreach (LibraryItemWithChunks item in notShown)
                sb.AppendLine($"- {item.Item.Name} ({item.Item.Type}), id: {item.Item.Id}, relevance {item.Score:F2}");
        }

        return sb.ToString();
    }

    /// <summary>
    /// Which passages of each hit fit in the token budget, added round-robin
    /// </summary>
    private static List<string>[] PickWithinBudget(List<string>[] passages, int tokenBudget)
    {
        List<string>[] included = [.. passages.Select(_ => new List<string>())];
        int used = 0;

        for (int round = 0; round < passages.Max(p => p.Count); round++)
        {
            for (int i = 0; i < passages.Length; i++)
            {
                if (round >= passages[i].Count) continue;

                string passage = passages[i][round];
                int cost = EstimateTokens(passage);
                if (used + cost > tokenBudget) return included;

                included[i].Add(passage);
                used += cost;
            }
        }

        return included;
    }

    private async Task<string> HandleSearchAsync(LibraryService libraryService, ProjectService projectService, JsonDocument args, string userQuestion, ChatToolContext context, CancellationToken ct)
    {
        string query = args.RootElement.GetProperty("query").GetString() ?? userQuestion;
        string? typeFilter = args.RootElement.TryGetProperty("type", out var t) ? t.GetString() : null;
        int limit = args.RootElement.TryGetProperty("limit", out var l) ? Math.Clamp(l.GetInt32(), 1, 30) : 15;

        Guid[]? projectItems = context.ProjectId is Guid id ? await projectService.GetTreeItemIdsAsync(id) : null;
        bool projectOnly = projectItems != null && !context.IncludeLibrary;

        logger.Debug("LLM searching for: {Query} (type={Type}, limit={Limit})", query, typeFilter ?? "any", limit);
        await hubContext.Clients.Client(context.ConnectionId).ChatToolStatus("search_library", $"Searching: {query}");

        // With library search on, a project chat searches twice, with the same embedding
        float[] embedding = await embeddingService.GenerateEmbedding(query);

        if (projectItems == null)
            return await SearchAndFormatAsync(libraryService, query, embedding, limit, typeFilter, null, null, SearchResultTokenBudget);

        if (projectOnly)
        {
            // An empty id filter means no filter at all, which a project-only search must never fall back to
            List<LibraryItemWithChunks> found = projectItems!.Length == 0 ? [] :
                await libraryService.SearchContentAsync(query, limit, projectItems, typeFilter, crop: false, queryEmbedding: embedding);
            float? projectBest = found.Where(r => r.Score >= RelevanceThreshold).Max(r => (float?)r.Score);

            List<LibraryItemWithChunks> elsewhereLib = await libraryService.SearchContentAsync(query, LibraryHintLimit, null, typeFilter, projectItems, chunksPerParent: 1, queryEmbedding: embedding);
            await hubContext.Clients.Client(context.ConnectionId).ChatLibraryHint(projectBest != null, PickLibraryHints(elsewhereLib, projectBest));

            return projectItems.Length == 0
                ? "This project has no library items yet."
                : await FormatWithTextsAsync(libraryService, found, SearchResultTokenBudget);
        }

        if (projectItems.Length == 0)
        {
            string library = await SearchAndFormatAsync(libraryService, query, embedding, limit, typeFilter, null, null, SearchResultTokenBudget);
            return $"This project has no library items yet. Matches from the whole library, none of them in this project:\n\n{library}";
        }

        string inProject = await SearchAndFormatAsync(libraryService, query, embedding, limit, typeFilter, projectItems, null, SearchResultTokenBudget - ElsewhereTokenBudget);
        string elsewhere = await SearchAndFormatAsync(libraryService, query, embedding, ElsewhereSearchLimit, typeFilter, null, projectItems, ElsewhereTokenBudget);

        string formatted = $"IN THIS PROJECT:\n{inProject.TrimEnd()}\n\nELSEWHERE IN THE LIBRARY (not in this project):\n{elsewhere.TrimEnd()}";
        logger.Verbose("Search tool result: {Result}", formatted);
        return formatted;
    }

    private static async Task<string> SearchAndFormatAsync(LibraryService libraryService, string query, float[] embedding, int limit, string? typeFilter, Guid[]? onlyIds, Guid[]? excludeIds, int tokenBudget)
        => await FormatWithTextsAsync(libraryService, await libraryService.SearchContentAsync(query, limit, onlyIds, typeFilter, excludeIds, crop: false, queryEmbedding: embedding), tokenBudget);

    private static async Task<string> FormatWithTextsAsync(LibraryService libraryService, List<LibraryItemWithChunks> results, int tokenBudget)
    {
        Dictionary<Guid, ResourceText> texts = await libraryService.GetResourceTextsAsync(results
            .Where(r => r.Score >= RelevanceThreshold && r.MatchedChunks.Any(c => c.StartChar != null))
            .Select(r => r.Item.Id));

        return FormatSearchResults(results, texts, tokenBudget);
    }

    /// <summary>
    /// Which library matches outside the project to offer: any relevant one when the project had nothing relevant,
    /// otherwise only ones about as relevant as the project's best hit. The model isn't told about them; the chat UI
    /// shows them, so the offer doesn't depend on the model passing it on
    /// </summary>
    internal static LibraryHintItem[] PickLibraryHints(IEnumerable<LibraryItemWithChunks> elsewhere, float? projectBest)
    {
        float minScore = projectBest is float best ? Math.Max(best - LibraryHintMargin, RelevanceThreshold) : RelevanceThreshold;
        return [.. elsewhere.Where(r => r.Score >= minScore).Select(r => new LibraryHintItem(r.Item.Id, r.Item.Name, r.Item.Type))];
    }

    private async Task<string> HandleBrowseLibraryAsync(LibraryService libraryService, TaxonomySearchIndexService taxonomySearchIndexService, ProjectService projectService, JsonDocument args, ChatToolContext context, CancellationToken ct)
    {
        string[] regionNames = GetStringArray(args, "regionNames");
        string[] resourceTypeNames = GetStringArray(args, "resourceTypeNames");
        string[] journalNames = GetStringArray(args, "journalNames");
        string? pubdateMin = args.RootElement.TryGetProperty("pubdateMin", out var pdMin) ? pdMin.GetString() : null;
        string? pubdateMax = args.RootElement.TryGetProperty("pubdateMax", out var pdMax) ? pdMax.GetString() : null;
        int limit = args.RootElement.TryGetProperty("limit", out var l) ? Math.Clamp(l.GetInt32(), 1, 50) : 20;

        (string Name, string Type)[] facetQueries = [
            .. regionNames.Select(n => (n, RegionService.TypeTag)),
            .. resourceTypeNames.Select(n => (n, ResourceTypeService.TypeTag)),
            .. journalNames.Select(n => (n, JournalService.TypeTag))
        ];

        (Guid? Id, string? MatchedName)[] resolved = await taxonomySearchIndexService.SearchManyAsync(facetQueries);

        List<string> unresolved = [];
        List<string> fuzzyMatches = [];
        int cursor = 0;

        string[] ExtractIds(string[] names, string label)
        {
            List<string> ids = [];
            foreach (string name in names)
            {
                (Guid? id, string? matchedName) = resolved[cursor++];

                if (!id.HasValue)
                {
                    unresolved.Add($"{label} '{name}'");
                    continue;
                }

                ids.Add(id.Value.ToString());

                if (!string.Equals(name, matchedName, StringComparison.OrdinalIgnoreCase))
                    fuzzyMatches.Add($"{label} '{name}' matched '{matchedName}'");
            }

            return [.. ids];
        }

        string[] regionIds = ExtractIds(regionNames, "region");
        string[] resourceTypeIds = ExtractIds(resourceTypeNames, "resource type");
        string[] journalIds = ExtractIds(journalNames, "journal");

        logger.Information(
            "LLM browsing library: regions=[{RegionNames}]->{RegionIds}, resourceTypes=[{ResourceTypeNames}]->{ResourceTypeIds}, journals=[{JournalNames}]->{JournalIds}, pubdateMin={PubdateMin}, pubdateMax={PubdateMax}, unresolved=[{Unresolved}]",
            string.Join(", ", regionNames), string.Join(", ", regionIds),
            string.Join(", ", resourceTypeNames), string.Join(", ", resourceTypeIds),
            string.Join(", ", journalNames), string.Join(", ", journalIds),
            pubdateMin, pubdateMax, string.Join(", ", unresolved));

        bool anyFacetFullyUnresolved =
            (regionNames.Length > 0 && regionIds.Length == 0) ||
            (resourceTypeNames.Length > 0 && resourceTypeIds.Length == 0) ||
            (journalNames.Length > 0 && journalIds.Length == 0);

        if (anyFacetFullyUnresolved)
            return $"No matching resources found. Could not resolve {string.Join(", ", unresolved)} — no match found in the library.";

        await hubContext.Clients.Client(context.ConnectionId).ChatToolStatus("browse_library", "Browsing library...");

        LibraryFilterOptions filters = new()
        {
            TypeFilter = ["resource"],
            RegionFilter = regionIds,
            ResourceTypeFilter = resourceTypeIds,
            JournalFilter = journalIds,
            PubdateMin = pubdateMin,
            PubdateMax = pubdateMax
        };
        bool dateFiltered = pubdateMin != null || pubdateMax != null;

        StringBuilder sb = new();

        if (unresolved.Count > 0)
            sb.AppendLine($"Note: could not resolve {string.Join(", ", unresolved)} — no match found in the library.");

        if (fuzzyMatches.Count > 0)
            sb.AppendLine($"Note: some names were matched approximately - {string.Join("; ", fuzzyMatches)}. Mention this to the user if the results don't look right.");

        Guid[]? projectItems = context.ProjectId is Guid id ? await projectService.GetTreeItemIdsAsync(id) : null;

        if (projectItems == null || !context.IncludeLibrary)
        {
            // An empty onlyIds matches nothing, so an empty project-only browse finds nothing rather than everything
            (LibraryItem[] items, int total) = await libraryService.BrowseAsync(filters, limit, onlyIds: projectItems, ct: ct);
            AppendBrowseResults(sb, items, total, dateFiltered);
            return sb.ToString();
        }

        sb.AppendLine("IN THIS PROJECT:");
        (LibraryItem[] inProject, int inProjectTotal) = await libraryService.BrowseAsync(filters, limit, onlyIds: projectItems, ct: ct);
        AppendBrowseResults(sb, inProject, inProjectTotal, dateFiltered);

        sb.AppendLine();
        sb.AppendLine("ELSEWHERE IN THE LIBRARY (not in this project):");
        (LibraryItem[] elsewhere, int elsewhereTotal) = await libraryService.BrowseAsync(filters, BrowseElsewhereLimit, excludeIds: projectItems, ct: ct);
        AppendBrowseResults(sb, elsewhere, elsewhereTotal, dateFiltered);

        return sb.ToString();
    }

    private async Task<string> HandleListFacetsAsync(LibraryService libraryService, TaxonomySearchIndexService taxonomySearchIndexService, ProjectService projectService, JsonDocument args, ChatToolContext context, CancellationToken ct)
    {
        (LibraryFacet Facet, string TypeTag, string Singular, string Plural)? kind = GetOptionalString(args, "facet") switch
        {
            "region" => (LibraryFacet.Region, RegionService.TypeTag, "region", "regions"),
            "journal" => (LibraryFacet.Journal, JournalService.TypeTag, "journal", "journals"),
            "resourceType" => (LibraryFacet.ResourceType, ResourceTypeService.TypeTag, "resource type", "resource types"),
            _ => null
        };
        if (kind is not {} k)
            return "Error: facet must be \"region\", \"journal\" or \"resourceType\"";

        string? query = GetOptionalString(args, "query")?.Trim();
        if (string.IsNullOrEmpty(query)) query = null;

        logger.Debug("LLM listing {Facet} values, query={Query}", k.Facet, query);
        await hubContext.Clients.Client(context.ConnectionId).ChatToolStatus("list_facets", $"Looking up {k.Plural}");

        // A project chat counts the project's resources; with library search on, the whole library's too
        Guid[]? projectItems = context.ProjectId is Guid projectId ? await projectService.GetTreeItemIdsAsync(projectId) : null;
        Dictionary<Guid, int>? inProject = projectItems == null ? null : await libraryService.CountFacetAsync(k.Facet, projectItems, ct);
        Dictionary<Guid, int>? inLibrary = projectItems != null && !context.IncludeLibrary ? null : await libraryService.CountFacetAsync(k.Facet, ct: ct);
        Dictionary<Guid, int> main = (inProject ?? inLibrary)!;

        Guid[] ids;
        int total;
        if (query != null)
        {
            // Matched by name, so values no resource has yet show too: the model then knows the name exists
            (ids, total) = await taxonomySearchIndexService.SearchAsync(query, k.TypeTag, 1, FacetListLimit);
        }
        else
        {
            // With library search on, values only used outside the project are listed too, after the project's
            Dictionary<Guid, int> used = inLibrary ?? main;
            ids = [.. used.Keys.OrderByDescending(id => main.GetValueOrDefault(id)).ThenByDescending(id => used[id]).Take(FacetListLimit)];
            total = used.Count;
        }

        if (ids.Length == 0)
            return query != null ? $"No {k.Plural} match \"{query}\"."
                : inLibrary == null ? $"No resources in this project have a {k.Singular} yet."
                : $"No resources have a {k.Singular} yet.";

        Dictionary<Guid, string> names = await libraryService.GetFacetNamesAsync(k.Facet, ids, ct);

        string where = inProject == null ? "the library" : inLibrary == null ? "this project" : "this project and in the whole library";
        string shown = total > ids.Length ? $" ({ids.Length} of {total} shown)" : "";
        string title = char.ToUpperInvariant(k.Plural[0]) + k.Plural[1..];

        StringBuilder sb = new();
        sb.AppendLine(query != null
            ? $"{title} whose name matches \"{query}\" (approximate matching), with their number of resources in {where}{shown}:"
            : $"{title} in {where}, most-used first{shown}:");

        foreach (Guid id in ids)
        {
            // The search index can be briefly out of step with the database
            if (!names.TryGetValue(id, out string? name)) continue;

            string counts = inProject != null && inLibrary != null
                ? $"{inProject.GetValueOrDefault(id)} in this project, {inLibrary.GetValueOrDefault(id)} in the whole library"
                : ResourceCount(main.GetValueOrDefault(id));
            sb.AppendLine($"- {name}: {counts}");
        }

        sb.AppendLine();
        sb.Append("Use these exact names in browse_library.");

        return sb.ToString();
    }

    private static string ResourceCount(int count) => count == 1 ? "1 resource" : $"{count} resources";

    private static void AppendBrowseResults(StringBuilder sb, LibraryItem[] items, int totalCount, bool dateFiltered)
    {
        if (items.Length == 0)
        {
            sb.AppendLine("No matching resources found.");
            return;
        }

        if (totalCount > items.Length)
            sb.AppendLine($"{totalCount} matches, showing the {items.Length} most recently published. Narrow the filters to see the others.");

        foreach (LibraryItem item in items)
        {
            sb.AppendLine($"{item.Name} ({item.Type})");
            sb.AppendLine($"Cite as: [SRC:{item.Id}]");

            if (item.PublicationDate.HasValue)
                sb.AppendLine($"Published: {FormatPublicationDate(item.PublicationDate, item.PublicationDatePrecision)}");
            else if (dateFiltered)
                sb.AppendLine("Published: unknown (undated resources are kept in date filters, so this one may fall outside the range)");

            if (!string.IsNullOrWhiteSpace(item.Description)) sb.AppendLine($"Description: {item.Description}");
            sb.AppendLine();
        }
    }

    private async Task<string> HandleFindSimilarResourcesAsync(ChunkSearchIndexService chunkSearchIndexService, LibraryService libraryService, ProjectService projectService, JsonDocument args, ChatToolContext context, CancellationToken ct)
    {
        if (!args.RootElement.TryGetProperty("id", out var idProp) || !Guid.TryParse(idProp.GetString(), out var resourceId))
            return "Error: invalid or missing id";

        int limit = args.RootElement.TryGetProperty("limit", out var l) ? Math.Clamp(l.GetInt32(), 1, 20) : 10;

        logger.Information("LLM finding resources similar to: {ResourceId}", resourceId);
        await hubContext.Clients.Client(context.ConnectionId).ChatToolStatus("find_similar_resources", "Finding similar resources...");

        List<(Guid ResourceId, float Score)> results = await chunkSearchIndexService.RecommendSimilarAsync(resourceId, limit, SearchTuning.SimilarResourceThreshold);
        logger.Debug("find_similar_resources matched {Count} resources: {Scores}", results.Count, string.Join(", ", results.Select(r => $"{r.ResourceId}={r.Score:F2}")));
        if (results.Count == 0) return "No similar resources found.";

        // The library view leaves out trashed resources
        Dictionary<Guid, LibraryItem> lookup = (await libraryService.GetLibraryItemsByIdsAsync([.. results.Select(r => r.ResourceId)])).ToDictionary(i => i.Id);
        ProjectScope projectScope = await GetProjectScopeAsync(projectService, context);

        StringBuilder sb = new();
        int hidden = 0;

        foreach ((Guid id, float score) in results)
        {
            if (!lookup.TryGetValue(id, out LibraryItem? item)) continue;
            if (!projectScope.Allows(id)) { hidden++; continue; }

            sb.AppendLine($"{item.Name} (resource){projectScope.Label(id)}");
            sb.AppendLine($"Cite as: [SRC:{item.Id}]");
            sb.AppendLine($"Similarity: {score:F2}");
            sb.AppendLine();
        }

        if (hidden > 0)
            sb.AppendLine($"{hidden} similar resources elsewhere in the library are hidden because {LibraryOff}");

        return sb.Length > 0 ? sb.ToString() : "No similar resources found.";
    }

    private async Task<string> HandleSearchItemContentAsync(LibraryService libraryService, ProjectService projectService, JsonDocument args, ChatToolContext context, CancellationToken ct)
    {
        if (!args.RootElement.TryGetProperty("id", out var idProp) || !Guid.TryParse(idProp.GetString(), out var itemId))
            return "Error: invalid or missing id";

        string query = args.RootElement.TryGetProperty("query", out var q) ? q.GetString() ?? "" : "";
        if (string.IsNullOrWhiteSpace(query))
            return "Error: query is required";

        // Checked before the project, since persons and organisations are open to every chat
        LibraryItem? item = (await libraryService.GetLibraryItemsByIdsAsync([itemId])).FirstOrDefault();
        if (item != null && item.Type != "resource")
            return $"Error: this is a {item.Type}, which has no text to search. Use get_item_details for what's known about it.";
        
        if (!(await GetProjectScopeAsync(projectService, context)).Allows(itemId))
            return $"Error: this resource isn't in this project, and {LibraryOff}";

        await hubContext.Clients.Client(context.ConnectionId).ChatToolStatus("search_item_content", $"Searching item content: {query}");

        List<LibraryItemWithChunks> results = await libraryService.SearchContentAsync(query, 1, [itemId], "resource", chunksPerParent: 8, crop: false);
        LibraryItemWithChunks? match = results.FirstOrDefault(r => r.Item.Id == itemId);

        if (match == null || match.MatchedChunks.Count == 0)
            return "No relevant content found within this item.";

        ResourceText? text = match.MatchedChunks.Any(c => c.StartChar != null)
            ? (await libraryService.GetResourceTextsAsync([itemId])).GetValueOrDefault(itemId)
            : null;

        var sb = new StringBuilder();
        sb.AppendLine($"Cite as: [SRC:{match.Item.Id}]");
        sb.AppendLine();
        sb.AppendLine(string.Join("\n---\n", SourcePassages.Build(match.MatchedChunks, text)));
        return sb.ToString();
    }

    private async Task<string> HandleReadLibraryItemAsync(LibraryService libraryService, ProjectService projectService, JsonDocument args, ChatToolContext context)
    {
        if (!args.RootElement.TryGetProperty("id", out var idProp) || !Guid.TryParse(idProp.GetString(), out Guid id))
            return "Error: invalid or missing id";

        if (!(await GetProjectScopeAsync(projectService, context)).Allows(id))
            return $"Error: this resource isn't in this project, and {LibraryOff}";

        // The library view leaves out trashed resources
        LibraryItem? item = (await libraryService.GetLibraryItemsByIdsAsync([id])).FirstOrDefault();
        if (item == null || item.Type != "resource")
            return "Error: resource not found. Only resources have a text to read; use get_item_details for persons and organisations";

        ResourceText? text = (await libraryService.GetResourceTextsAsync([id])).GetValueOrDefault(id);
        if (text == null || string.IsNullOrWhiteSpace(text.Text))
            return "This resource has no stored text (no file, or its text isn't extracted yet). Use get_item_details for its description";

        string? pages = GetOptionalString(args, "pages");
        int? offset = GetOptionalInt(args, "offset");
        int? limit = GetOptionalInt(args, "limit");
        logger.Debug("LLM reading {Name} ({Id}): pages={Pages}, offset={Offset}, limit={Limit}", item.Name, id, pages, offset, limit);

        await hubContext.Clients.Client(context.ConnectionId).ChatToolStatus("read_library_item", $"Reading {item.Name}");

        return DocumentReader.Read(item.Name, $"Cite as: [SRC:{item.Id}]", text.Text, text.PageStarts, pages, offset, limit);
    }

    private static string? GetOptionalString(JsonDocument args, string name)
        => args.RootElement.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static int? GetOptionalInt(JsonDocument args, string name)
        => args.RootElement.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out int value) ? value : null;

    private async Task<string> HandleGetItemDetailsAsync(ResourceService resourceService, PersonService personService, OrganisationService organisationService, ProjectService projectService, JsonDocument args, ChatToolContext context, CancellationToken ct = default)
    {
        if (!args.RootElement.TryGetProperty("id", out var idProp) || !Guid.TryParse(idProp.GetString(), out var id))
            return "Error: invalid or missing ID";

        string type = args.RootElement.TryGetProperty("type", out var tp) ? tp.GetString() ?? "" : "";

        await hubContext.Clients.Client(context.ConnectionId).ChatToolStatus("get_item_details", "Getting details...");

        StringBuilder sb = new();

        switch (type)
        {
            case "resource":
                ResourceDetailDto? r = await resourceService.GetDetailAsync(id, ct);
                if (r == null || r.Trashed) return "Error: resource not found";

                ProjectScope projectScope = await GetProjectScopeAsync(projectService, context);
                if (!projectScope.Allows(r.Id)) return $"Error: this resource isn't in this project, and {LibraryOff}";

                sb.AppendLine($"Title: {r.Title}");
                sb.AppendLine($"Cite as: [SRC:{r.Id}]");
                if (projectScope.IsOutside(r.Id)) sb.AppendLine("Not in this project yet");
                AppendField(sb, "Type", r.TypeName);
                AppendField(sb, "Published", FormatPublicationDate(r.PublicationDate, r.PublicationDatePrecision));
                AppendField(sb, "Journal", r.JournalName);
                AppendField(sb, "Publication code", r.PublicationCode);
                AppendField(sb, "Language", r.LanguageCode);
                AppendField(sb, "Source URL", r.SourceUrl);
                AppendField(sb, "Description", r.Description);
                AppendField(sb, "Abstract", r.Abstract);
                AppendField(sb, "Note from the team", r.Note);
                AppendList(sb, "Authors", r.Authors.Select(a => a.FileType == "organisation" ? $"{a.Name} (organisation)" : a.Name));
                AppendList(sb, "Organisations", r.Organisations.Select(WithRole));
                AppendList(sb, "Related persons", r.RelatedPersons.Select(WithRole));
                AppendList(sb, "Regions", r.Regions.Select(x => x.Name));
                AppendList(sb, "Tags", r.Tags.Select(x => x.Name));
                break;

            case "person":
                PersonDetailDto? p = await personService.GetDetailAsync(id, ct);
                if (p == null || p.Trashed) return "Error: person not found";

                sb.AppendLine($"Name: {p.Name}");
                sb.AppendLine($"Cite as: [SRC:{p.Id}]");
                AppendList(sb, "Also known as", p.Aliases);
                AppendField(sb, "Occupation", p.Occupation);
                AppendField(sb, "Description", p.Description);
                AppendField(sb, "Email", p.EmailAddress);
                AppendField(sb, "LinkedIn", p.Linkedin);
                AppendList(sb, "Organisations", p.RelatedOrganisations.Select(WithRole));
                sb.AppendLine("Use find_related_items for their resources and connections");
                break;

            case "organisation":
                OrganisationDetailDto? o = await organisationService.GetDetailAsync(id, ct);
                if (o == null || o.Trashed) return "Error: organisation not found";

                sb.AppendLine($"Name: {o.Name}");
                sb.AppendLine($"Cite as: [SRC:{o.Id}]");
                AppendList(sb, "Also known as", o.Aliases);
                AppendField(sb, "Website", o.Website);
                AppendField(sb, "Email", o.EmailAddress);
                AppendField(sb, "Description", o.Description);
                AppendList(sb, "Members", o.Persons.Select(WithRole));
                sb.AppendLine("Use find_related_items for its resources and connections");
                break;

            default:
                return "Error: unknown item type";
        }

        return sb.ToString();
    }

    private async Task<string> HandleFindRelatedItemsAsync(ResourceService resourceService, PersonService personService, OrganisationService organisationService, LibraryService libraryService, ProjectService projectService, JsonDocument args, ChatToolContext context, CancellationToken ct = default)
    {
        if (!args.RootElement.TryGetProperty("id", out var idProp) || !Guid.TryParse(idProp.GetString(), out var id))
            return "Error: invalid or missing ID";

        string type = args.RootElement.TryGetProperty("type", out var tp) ? tp.GetString() ?? "" : "";
        await hubContext.Clients.Client(context.ConnectionId).ChatToolStatus("find_related_items", "Finding related items...");

        string header;
        (string Heading, RelationItemDto[] Items, bool Resources)[] groups;

        switch (type)
        {
            case "resource":
                ResourceDetailDto? r = await resourceService.GetDetailAsync(id, ct);
                if (r == null || r.Trashed) return "Error: resource not found";

                header = $"Related items for resource: {r.Title} [SRC:{r.Id}]";
                groups = [
                    ("Authors", r.Authors, false),
                    ("Organisations", r.Organisations, false),
                    ("Persons", r.RelatedPersons, false)
                ];
                break;

            case "person":
                PersonDetailDto? p = await personService.GetDetailAsync(id, ct);
                if (p == null || p.Trashed) return "Error: person not found";

                header = $"Related items for person: {p.Name} [SRC:{p.Id}]";
                groups = [
                    ("Resources they authored", p.Authored, true),
                    ("Other resources they're linked to", p.RelatedResources, true),
                    ("Organisations", p.RelatedOrganisations, false),
                    ("Related persons", [.. p.SourcePersons, .. p.TargetPersons], false)
                ];
                break;

            case "organisation":
                OrganisationDetailDto? o = await organisationService.GetDetailAsync(id, ct);
                if (o == null || o.Trashed) return "Error: organisation not found";

                header = $"Related items for organisation: {o.Name} [SRC:{o.Id}]";
                groups = [
                    ("Resources it authored", o.Authored, true),
                    ("Other resources it's linked to", o.RelatedResources, true),
                    ("Members", o.Persons, false),
                    ("Related organisations", [.. o.SourceOrganisations, .. o.TargetOrganisations], false)
                ];
                break;

            default:
                return "Error: unknown item type";
        }

        // The detail queries are shared with the inspector and include trashed items, which the chat must not see
        HashSet<Guid> live = await libraryService.GetLiveItemIdsAsync(groups.SelectMany(g => g.Items).Select(i => i.Id), ct);
        ProjectScope projectScope = await GetProjectScopeAsync(projectService, context);

        StringBuilder sb = new();
        sb.AppendLine(header);
        bool any = false;
        int hidden = 0;

        foreach ((string heading, RelationItemDto[] items, bool resources) in groups)
        {
            // One line per item: an item linked twice (e.g. as production and as subject) lists both roles
            List<IGrouping<Guid, RelationItemDto>> linked = [.. items
                .Where(i => live.Contains(i.Id))
                .GroupBy(i => i.Id)
                .OrderBy(g => g.First().Name, StringComparer.OrdinalIgnoreCase)];
            List<IGrouping<Guid, RelationItemDto>> shown = resources ? [.. linked.Where(g => projectScope.Allows(g.Key))] : linked;
            hidden += linked.Count - shown.Count;
            if (shown.Count == 0) continue;

            any = true;
            sb.AppendLine();
            sb.AppendLine($"{heading} ({shown.Count})");

            foreach (IGrouping<Guid, RelationItemDto> item in shown)
            {
                RelationItemDto first = item.First();
                string name = first.FileType == "organisation" ? $"{first.Name} (organisation)" : first.Name;
                string[] roles = [.. item.Select(i => i.Role ?? i.Relation).OfType<string>().Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)];
                string where = resources ? projectScope.Label(item.Key) : "";

                sb.AppendLine(roles.Length > 0 ? $"- {name} ({string.Join(", ", roles)}){where} [SRC:{item.Key}]" : $"- {name}{where} [SRC:{item.Key}]");
            }
        }

        if (hidden > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"{hidden} more linked resources are elsewhere in the library, hidden because {LibraryOff}");
        }
        else if (!any) sb.AppendLine("No related items found");

        return sb.ToString();
    }

    private async Task<string> HandleFindExpertsAsync(LibraryService libraryService, ProjectService projectService, JsonDocument args, ChatToolContext context, CancellationToken ct)
    {
        string? topic = GetOptionalString(args, "topic")?.Trim();
        if (string.IsNullOrEmpty(topic))
            return "Error: missing topic";

        logger.Debug("LLM finding experts on: {Topic}", topic);
        await hubContext.Clients.Client(context.ConnectionId).ChatToolStatus("find_experts", $"Finding experts on {topic}");

        Guid[]? projectItems = context.ProjectId is Guid projectId ? await projectService.GetTreeItemIdsAsync(projectId) : null;
        ProjectScope scope = projectItems == null ? ProjectScope.WholeLibrary : new ProjectScope([.. projectItems], context.IncludeLibrary);
        Guid[]? onlyIds = projectItems != null && !context.IncludeLibrary ? projectItems : null;

        // An empty id filter means no filter at all, which a project-only search must never fall back to
        if (onlyIds is { Length: 0 })
            return "This project has no library items yet.";

        float[] embedding = await embeddingService.GenerateEmbedding(topic);
        List<LibraryItemWithChunks> resources = await libraryService.SearchContentAsync(topic, ExpertResourceLimit, onlyIds, "resource", chunksPerParent: 1, queryEmbedding: embedding);
        List<(LibraryItem Person, float Score)> profiles = await libraryService.SearchPersonProfilesAsync(topic, embedding, ExpertProfileLimit, onlyIds);

        List<ExpertRanking.Hit> hits = [.. resources
            .Where(r => r.Score >= RelevanceThreshold)
            .Select(r => new ExpertRanking.Hit(r.Item.Id, r.Item.Name, r.Score, r.Item.PublicationDate))];
        Dictionary<Guid, (string Name, float Score)> profileMatches = profiles
            .Where(p => p.Score >= RelevanceThreshold)
            .ToDictionary(p => p.Person.Id, p => (p.Person.Name, p.Score));

        string where = onlyIds != null ? "this project" : projectItems != null ? "this project and the rest of the library" : "the library";
        if (hits.Count == 0 && profileMatches.Count == 0)
            return $"No resources or persons in {where} match \"{topic}\".";

        List<ResourceLink> links = await libraryService.GetResourceLinksAsync([.. hits.Select(h => h.ResourceId)], ct);
        DateTime now = DateTime.UtcNow;

        // Authors and contributors are the experts; persons the resources are only about come separately
        List<ExpertRanking.Candidate> persons = [.. ExpertRanking.Rank(hits, links.Where(l => l.ItemType == "person" && l.Kind != LinkKind.Subject), now, profileMatches).Take(ExpertPersonLimit)];
        HashSet<Guid> personIds = [..persons.Select(p => p.Id)];
        List<ExpertRanking.Candidate> subjects = [.. ExpertRanking.Rank(hits, links.Where(l => l.ItemType == "person" && l.Kind == LinkKind.Subject), now)
            .Where(s => !personIds.Contains(s.Id)).Take(ExpertSubjectLimit)];
        List<ExpertRanking.Candidate> organisations = [.. ExpertRanking.Rank(hits, links.Where(l => l.ItemType == "organisation"), now).Take(ExpertOrganisationLimit)];

        Dictionary<Guid, PersonProfile> personProfiles = await libraryService.GetPersonProfilesAsync(personIds, ct);
        Dictionary<Guid, List<OrganisationMember>> members = await libraryService.GetOrganisationMembersAsync(organisations.Select(o => o.Id), ct);

        StringBuilder sb = new();
        sb.AppendLine($"Experts on \"{topic}\", from {hits.Count} relevant resources in {where}. Ranked by how relevant and how recent their work is, with the reasons under each.");

        if (persons.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("PERSONS:");
            for (int i = 0; i < persons.Count; i++)
            {
                ExpertRanking.Candidate person = persons[i];
                string profile = personProfiles.TryGetValue(person.Id, out PersonProfile? p) ? FormatProfile(p) : "";
                sb.AppendLine($"{i + 1}. {person.Name}{profile} [SRC:{person.Id}]");
                sb.AppendLine($"   Why: {ExpertRanking.Reasons(person)}");
                AppendTopWork(sb, person, scope, now);
            }
        }

        if (organisations.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("ORGANISATIONS (a starting point for contact):");
            for (int i = 0; i < organisations.Count; i++)
            {
                ExpertRanking.Candidate organisation = organisations[i];
                sb.AppendLine($"{i + 1}. {organisation.Name} [SRC:{organisation.Id}]");
                sb.AppendLine($"   Why: {ExpertRanking.Reasons(organisation)}");

                // The persons already suggested above first: they're the likeliest contacts there
                OrganisationMember[] shown = [.. (members.GetValueOrDefault(organisation.Id) ?? [])
                    .OrderByDescending(m => personIds.Contains(m.Id))
                    .ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
                    .Take(ExpertMembersShown)];
                if (shown.Length > 0)
                    sb.AppendLine($"   People the library links to it: {string.Join(", ", shown.Select(m => m.Role is { Length: > 0 } role ? $"{m.Name} ({role}) [SRC:{m.Id}]" : $"{m.Name} [SRC:{m.Id}]"))}");

                AppendTopWork(sb, organisation, scope, now);
            }
        }

        if (subjects.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("ONLY THE SUBJECT OF RELEVANT RESOURCES (the resources are about them; before suggesting one as an expert, check with search_item_content on that resource and their name whether it presents them as one):");
            foreach (ExpertRanking.Candidate subject in subjects)
                sb.AppendLine($"- {subject.Name} [SRC:{subject.Id}]: subject of {string.Join("; ", ExpertRanking.TopWork(subject, ExpertTopWork, now).Select(h => FormatWork(h, scope)))}");
        }

        if (persons.Count == 0 && organisations.Count == 0 && subjects.Count == 0)
        {
            sb.AppendLine();
            sb.AppendLine("The relevant resources have no persons or organisations linked to them.");
        }

        return sb.ToString().TrimEnd();
    }

    private static string FormatProfile(PersonProfile profile)
    {
        string[] parts = [.. new[] { profile.Occupation }.OfType<string>().Where(s => s.Length > 0), .. profile.Organisations.Take(3)];
        return parts.Length > 0 ? $" ({string.Join("; ", parts)})" : "";
    }

    private static void AppendTopWork(StringBuilder sb, ExpertRanking.Candidate candidate, ProjectScope scope, DateTime now)
    {
        foreach (ExpertRanking.Hit hit in ExpertRanking.TopWork(candidate, ExpertTopWork, now))
            sb.AppendLine($"   - {FormatWork(hit, scope)}");
    }

    private static string FormatWork(ExpertRanking.Hit hit, ProjectScope scope)
        => $"{hit.Title} ({hit.PublicationDate?.Year.ToString() ?? "undated"}){scope.Label(hit.ResourceId)} [SRC:{hit.ResourceId}]";

    private static void AppendField(StringBuilder sb, string label, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value)) sb.AppendLine($"{label}: {value}");
    }

    private static void AppendList(StringBuilder sb, string label, IEnumerable<string> values)
    {
        string[] list = [.. values.Where(v => !string.IsNullOrWhiteSpace(v))];
        if (list.Length > 0) sb.AppendLine($"{label}: {string.Join(", ", list)}");
    }

    private static string WithRole(RelationItemDto item)
        => string.IsNullOrWhiteSpace(item.Role) ? item.Name : $"{item.Name} ({item.Role})";

    internal static string? FormatPublicationDate(DateTime? date, PublicationDatePrecision? precision) => date switch
    {
        null => null,
        DateTime d => precision switch
        {
            PublicationDatePrecision.Year => d.ToString("yyyy"),
            PublicationDatePrecision.Month => d.ToString("yyyy-MM"),
            _ => d.ToString("yyyy-MM-dd")
        }
    };

    private async Task<string> HandleSearchAttachmentContentAsync(ChatService chatService, JsonDocument args, ChatToolContext context, CancellationToken ct)
    {
        string query = GetOptionalString(args, "query")?.Trim() ?? "";
        if (query.Length == 0)
            return "Error: query is required";

        MessageAttachment? attachment = await GetChatAttachmentAsync(chatService, args, context);
        if (attachment == null)
            return "Error: attachment not found in this chat";

        await hubContext.Clients.Client(context.ConnectionId).ChatToolStatus("search_attachment_content", $"Searching attached file: {query}");
        string citeLine = $"Cite as: [ATTACH:{attachment.Id}]";

        // A small file is in the conversation whole already; this is only reached when the model searches it anyway
        if (!attachment.IsChunked)
            return string.IsNullOrEmpty(attachment.ExtractedText) 
                ? "No content available."
                : $"{citeLine}\n\n{DocumentReader.WithPageMarkers(attachment.ExtractedText, attachment.PageStarts)}";

        float[] queryEmbedding = await embeddingService.GenerateEmbedding(query);
        List<MatchedChunk> matches = await attachmentChunkSearchIndexService.SearchAsync(query, queryEmbedding, attachment.Id);
        if (matches.Count == 0)
            return "No relevant sections found for that query.";

        // Slices of stored text around each hit, with their pages or lines, like library passages. Files attached
        // before the text was kept show their chunks as they are
        List<string> passages = SourcePassages.Build(matches, attachment.ExtractedText, attachment.PageStarts);
        return $"{citeLine}\n\n{string.Join("\n---\n", passages)}";
    }

    private async Task<string> HandleReadAttachmentAsync(ChatService chatService, JsonDocument args, ChatToolContext context)
    {
        MessageAttachment? attachment = await GetChatAttachmentAsync(chatService, args, context);
        if (attachment == null)
            return "Error: attachment not found in this chat";
        if (string.IsNullOrWhiteSpace(attachment.ExtractedText))
            return "This file's full text isn't stored (it was attached before that was kept). Use search_attachment_content to look up sections.";

        string? pages = GetOptionalString(args, "pages");
        int? offset = GetOptionalInt(args, "offset");
        int? limit = GetOptionalInt(args, "limit");
        logger.Debug("LLM reading attachment {Name} ({Id}): pages={Pages}, offset={Offset}, limit={Limit}", attachment.FileName, attachment.Id, pages, offset, limit);

        await hubContext.Clients.Client(context.ConnectionId).ChatToolStatus("read_attachment", $"Reading {attachment.FileName}");

        return DocumentReader.Read(attachment.FileName, $"Cite as: [ATTACH:{attachment.Id}]", attachment.ExtractedText, attachment.PageStarts, pages, offset, limit);
    }

    /// <summary>The attachment the arguments name, if it belongs to this chat and the user hasn't removed it from the chat</summary>
    private static async Task<MessageAttachment?> GetChatAttachmentAsync(ChatService chatService, JsonDocument args, ChatToolContext context)
    {
        if (GetOptionalString(args, "attachmentId") is not string value || !Guid.TryParse(value, out Guid id))
            return null;

        MessageAttachment? attachment = await chatService.GetAttachmentByIdAsync(id);
        return attachment != null && attachment.ChatId == context.ChatId && !attachment.Detached ? attachment : null;
    }

    /// <summary>
    /// What this chat may use: only in a project chat, and only what the user can open in the app
    /// </summary>
    private static async Task<List<ProjectDocumentListItemDto>> GetViewableDocumentsAsync(ProjectDocumentService documentService, ChatToolContext context)
        => context.ProjectId is Guid rootId ? await documentService.ListAllAsync(rootId, context.UserId, context.IsOwner) : [];

    private async Task<string> HandleListProjectDocumentsAsync(ProjectDocumentService documentService, ProjectService projectService, ChatToolContext context)
    {
        await hubContext.Clients.Client(context.ConnectionId).ChatToolStatus("list_project_documents", "Listing project documents...");

        List<ProjectDocumentListItemDto> documents = await GetViewableDocumentsAsync(documentService, context);
        if (documents.Count == 0) return "This project has no documents you can access.";

        Dictionary<Guid, string> folders = (await projectService.GetAllFoldersAsync(context.ProjectId!.Value)).ToDictionary(f => f.Id, f => f.Title);

        StringBuilder sb = new();
        foreach (ProjectDocumentListItemDto document in documents.OrderByDescending(d => d.LatestVersion.UploadedOn))
        {
            ProjectDocumentVersionDto latest = document.LatestVersion;
            sb.AppendLine($"{document.Title} ({document.TypeName})");
            sb.AppendLine($"Cite as: [DOC:{document.Id}]");
            sb.AppendLine($"Folder: {(document.FolderId is Guid folderId && folders.TryGetValue(folderId, out string? folder) ? folder : "project root")}");
            sb.AppendLine($"Latest version: {latest.VersionNumber}, uploaded {latest.UploadedOn:yyyy-MM-dd} by {latest.UploadedBy.Name}");
            if (latest.EmbeddingStatus != EmbeddingStatus.Completed)
                sb.AppendLine("Content: not searchable yet (still processing, or processing failed)");
            sb.AppendLine();
        }

        return sb.ToString();
    }

    private async Task<string> HandleSearchProjectDocumentsAsync(ProjectDocumentService documentService, ProjectDocumentChunkSearchIndexService searchIndex, JsonDocument args, ChatToolContext context)
    {
        string query = args.RootElement.TryGetProperty("query", out var q) ? q.GetString() ?? "" : "";
        if (string.IsNullOrWhiteSpace(query)) return "Error: query is required";

        List<ProjectDocumentListItemDto> documents = await GetViewableDocumentsAsync(documentService, context);

        // Narrowing only ever narrows: an id the user can't open matches nothing
        if (args.RootElement.TryGetProperty("documentId", out var idProp) && idProp.ValueKind == JsonValueKind.String)
        {
            if (!Guid.TryParse(idProp.GetString(), out Guid documentId)) return "Error: invalid documentId";
            documents = [.. documents.Where(d => d.Id == documentId)];
        }

        // No documents means nothing to search, never an unfiltered search
        if (documents.Count == 0) return "No project documents you can access match that.";

        await hubContext.Clients.Client(context.ConnectionId).ChatToolStatus("search_project_documents", $"Searching project documents: {query}");

        float[] queryEmbedding = await embeddingService.GenerateEmbedding(query);
        List<ProjectDocumentHit> hits = await searchIndex.SearchAsync(query, queryEmbedding, [.. documents.Select(d => d.Id)],
            ProjectDocumentLimit, documents.Count == 1 ? PassagesInOneDocument : PassagesPerDocument);
        if (hits.Count == 0) return "No relevant sections found in the project documents.";

        // The text of the version the passages are from: right after an upload, the search still has the previous one
        Dictionary<Guid, ProjectDocumentVersion> versions = await documentService.GetVersionsAsync(hits.Select(h => h.VersionId));
        List<string>[] passages = [.. hits.Select(h => {
            ProjectDocumentVersion? version = versions.GetValueOrDefault(h.VersionId);
            return SourcePassages.Build(h.MatchedChunks, version?.ExtractedText, version?.PageStarts);
        })];
        List<string>[] included = PickWithinBudget(passages, SearchResultTokenBudget);

        Dictionary<Guid, ProjectDocumentListItemDto> byId = documents.ToDictionary(d => d.Id);
        StringBuilder sb = new();
        List<ProjectDocumentListItemDto> notShown = [];

        for (int i = 0; i < hits.Count; i++)
        {
            ProjectDocumentListItemDto document = byId[hits[i].DocumentId];
            if (included[i].Count == 0)
            {
                notShown.Add(document);
                continue;
            }

            int latest = document.LatestVersion.VersionNumber;
            int searched = versions.GetValueOrDefault(hits[i].VersionId)?.VersionNumber ?? latest;
            string versionLabel = searched == latest ? $"version {latest}" : $"version {searched}; the latest, version {latest}, isn't searchable yet";

            sb.AppendLine($"{document.Title} ({document.TypeName}), {versionLabel}");
            sb.AppendLine($"Cite as: [DOC:{document.Id}]");
            sb.AppendLine("Passages:");
            sb.AppendLine(string.Join("\n---\n", included[i]));
            sb.AppendLine();
        }

        if (notShown.Count > 0)
        {
            sb.AppendLine("More matches, not shown to keep this result small. Search again with one's documentId to read its relevant passages:");
            foreach (ProjectDocumentListItemDto document in notShown)
                sb.AppendLine($"- {document.Title} ({document.TypeName}), documentId: {document.Id}");
        }

        return sb.ToString();
    }

    private async Task<string> HandleReadProjectDocumentAsync(ProjectDocumentService documentService, JsonDocument args, ChatToolContext context)
    {
        if (!args.RootElement.TryGetProperty("documentId", out var idProp) || !Guid.TryParse(idProp.GetString(), out Guid documentId))
            return "Error: invalid or missing documentId";

        // The same check as opening it in the app, and only for documents of this chat's own project
        ProjectDocument? document = await documentService.GetAsync(documentId);
        if (document == null || document.ProjectId != context.ProjectId)
            return "Error: document not found in this project";

        bool isMember = await documentService.IsMemberAsync(document.ProjectId, context.UserId);
        if (ProjectDocumentService.GetAccessLevel(document, context.UserId, isMember, context.IsOwner) == null)
            return "Error: document not found in this project";

        await hubContext.Clients.Client(context.ConnectionId).ChatToolStatus("read_project_document", $"Reading {document.Title}");

        ProjectDocumentVersion latest = document.Versions!.MaxBy(v => v.VersionNumber)!;
        if (string.IsNullOrWhiteSpace(latest.ExtractedText))
            return "This document's text isn't available yet (still processing, or processing failed)";

        return DocumentReader.Read($"{document.Title} (version {latest.VersionNumber})", $"Cite as: [DOC:{document.Id}]", latest.ExtractedText, latest.PageStarts,
            GetOptionalString(args, "pages"), GetOptionalInt(args, "offset"), GetOptionalInt(args, "limit"));
    }

    internal static string[] GetStringArray(JsonDocument args, string propertyName)
    {
        if (!args.RootElement.TryGetProperty(propertyName, out var prop) || prop.ValueKind != JsonValueKind.Array)
            return [];

        return [.. prop.EnumerateArray().Select(e => e.GetString() ?? "").Where(s => !string.IsNullOrWhiteSpace(s))];
    }
}