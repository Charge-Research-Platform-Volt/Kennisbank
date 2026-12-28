using KnowledgeBank.Data;
using KnowledgeBank.Models;
using KnowledgeBank.Services.AI;
using KnowledgeBank.Services.Search;
using Microsoft.EntityFrameworkCore;

namespace KnowledgeBank.Services.Domain;

public class LibraryService(DatabaseContext db, LibrarySearchIndexService librarySearchIndexService, ChunkSearchIndexService chunkSearchIndexService, EmbeddingService embeddingService)
{
    private readonly Serilog.ILogger logger = Serilog.Log.ForContext<LibraryService>();

    public async Task<List<LibraryItemWithChunks>> SearchContentAsync(string query, int limit, Guid[]? idsFilter = null, string? typeFilter = null, Guid[]? excludeIds = null, int chunksPerParent = 3, bool crop = true, float[]? queryEmbedding = null)
    {
        queryEmbedding ??= await embeddingService.GenerateEmbedding(query);

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        List<ChunkSearchResult> chunkResults = await chunkSearchIndexService.SearchAsync(query, queryEmbedding, limit, idsFilter, typeFilter, excludeIds, chunksPerParent, crop);
        stopwatch.Stop();
        logger.Debug("Meilisearch chunk search took {ElapsedMs}ms for query: {Query}", stopwatch.ElapsedMilliseconds, query);

        Guid[] parentIds = chunkResults.Select(r => r.ParentId).ToArray();
        Dictionary<Guid, LibraryItem> itemLookup = await db.LibraryItems
            .Where(i => parentIds.Contains(i.Id))
            .ToDictionaryAsync(i => i.Id);

        return chunkResults
            .Where(r => itemLookup.ContainsKey(r.ParentId))
            .Select(r => new LibraryItemWithChunks
            {
                Item = itemLookup[r.ParentId],
                MatchedChunks = r.MatchedChunks,
                Score = r.Score
            })
            .ToList();
    }

    /// <summary>
    /// Persons whose occupation or description fits the topic, best first
    /// </summary>
    public async Task<List<(LibraryItem Person, float Score)>> SearchPersonProfilesAsync(string topic, float[] queryEmbedding, int limit, Guid[]? onlyIds = null)
    {
        List<(Guid Id, float Score)> hits = await librarySearchIndexService.SearchPersonProfilesAsync(topic, queryEmbedding, limit, onlyIds);

        Guid[] ids = [.. hits.Select(h => h.Id)];
        Dictionary<Guid, LibraryItem> persons = await db.LibraryItems.Where(i => ids.Contains(i.Id)).ToDictionaryAsync(i => i.Id);

        return [.. hits.Where(h => persons.ContainsKey(h.Id)).Select(h => (persons[h.Id], h.Score))];
    }

    public async Task<LibraryResult> GetLibraryAsync(LibraryRequest request)
    {
        Dictionary<string, object?> filters = BuildFilters(request.FilterOptions);

        // Start embedding to run concurrently with library search
        Task<float[]>? embeddingTask = string.IsNullOrWhiteSpace(request.Search) ? null : embeddingService.GenerateEmbedding(request.Search);

        Dictionary<string, int> typeCounts = await librarySearchIndexService.GetTypeFacetsAsync(request.Search ?? "", request.FilterOptions);

        if (!string.IsNullOrWhiteSpace(request.Search))
        {
            float[] queryEmbedding = await embeddingTask!;
            var (ids, searchTotalCount) = await librarySearchIndexService.SearchAsync(request.Search, request.FilterOptions, request.Page, request.PageSize, queryEmbedding);

            Dictionary<Guid, LibraryItem> itemLookup = await db.LibraryItems.Where(i => ids.Contains(i.Id)).ToDictionaryAsync(i => i.Id);

            return new LibraryResult
            {
                Items = [.. ids.Where(itemLookup.ContainsKey).Select(id => itemLookup[id])],
                TotalCount = searchTotalCount,
                Page = request.Page,
                PageSize = request.PageSize,
                SearchTerm = request.Search,
                TypeCounts = typeCounts
            };
        }

        IQueryable<LibraryItem> query = db.LibraryItems.AsQueryable();
        query = ApplyFilters(query, filters);
        query = ApplySorting(query, request.SortBy, request.SortDirection);

        int totalCount = await query.CountAsync();
        LibraryItem[] items = await query
            .Skip((request.Page - 1) * request.PageSize)
            .Take(request.PageSize)
            .ToArrayAsync();

        return new LibraryResult
        {
            Items = items,
            TotalCount = totalCount,
            Page =request.Page,
            PageSize = request.PageSize,
            TypeCounts = typeCounts
        };
    }

    public async Task<LibraryItem[]> GetLibraryItemsByIdsAsync(IEnumerable<Guid> ids)
        => await db.LibraryItems.Where(i => ids.Contains(i.Id)).ToArrayAsync();

    public async Task<Dictionary<Guid, List<RelationItemDto>>> GetAuthorNamesForResourcesAsync(IEnumerable<Guid> resourceIds)
    {
        Guid[] ids = [.. resourceIds];
        if (ids.Length == 0) return [];

        var rows = await db.ResourceAuthorRelations
            .Where(r => ids.Contains(r.ResourceId) && r.Author != null)
            .Select(r => new
            {
                r.ResourceId,
                r.AuthorId,
                AuthorName = r.Author!.Name,
                AuthorType = r.Author is Person ? "person" : "organisation"
            })
            .ToListAsync();

        return rows
            .GroupBy(r => r.ResourceId)
            .ToDictionary(
                g => g.Key,
                g => g.Select(r => new RelationItemDto { Id = r.AuthorId, Name = r.AuthorName, FileType = r.AuthorType }).ToList()
            );
    }

    /// <summary>The stored full texts of these resources, by resource id. Resources without one are left out.</summary>
    public async Task<Dictionary<Guid, ResourceText>> GetResourceTextsAsync(IEnumerable<Guid> resourceIds)
    {
        Guid[] ids = [.. resourceIds.Distinct()];
        if (ids.Length == 0) return [];

        return await db.ResourceTexts.AsNoTracking().Where(t => ids.Contains(t.ResourceId)).ToDictionaryAsync(t => t.ResourceId);
    }

    public async Task<bool> ItemExistsAsync(Guid id)
        => await db.LibraryItems.AnyAsync(i => i.Id == id);

    /// <summary>The IDs among these that are live library items. Trashed resources, persons and organisations are left out, like everywhere else in the library</summary>
    public async Task<HashSet<Guid>> GetLiveItemIdsAsync(IEnumerable<Guid> ids, CancellationToken ct = default)
    {
        Guid[] distinct = [.. ids.Distinct()];
        if (distinct.Length == 0) return [];

        return [.. await db.LibraryItems.Where(i => distinct.Contains(i.Id)).Select(i => i.Id).ToListAsync(ct)];
    }

    public async Task<TrashItem[]> GetTrashItemsAsync()
        => await db.TrashItems.OrderByDescending(x => x.TrashDate).ToArrayAsync();

    private IQueryable<LibraryItem> ApplyFilters(IQueryable<LibraryItem> query, Dictionary<string, object?> filters)
    {
        if (filters.TryGetValue("type", out var typeFilter) && typeFilter is string[] types && types.Length > 0)
            query = query.Where(x => types.Contains(x.Type));

        if (filters.TryGetValue("pubdate_min", out var minDateFilter) && minDateFilter is DateTime minDate)
            query = query.Where(x => x.PublicationDate == null || x.PublicationDate >= minDate);

        if (filters.TryGetValue("pubdate_max", out var maxDateFilter) && maxDateFilter is DateTime maxDate)
            query = query.Where(x => x.PublicationDate == null || x.PublicationDate < maxDate.AddDays(1));

        query = ApplyRelationFilter(query, filters, "tag_ids", "tag_filter_mode", "tag");
        query = ApplyRelationFilter(query, filters, "region_ids", "region_filter_mode", "region");

        if (filters.TryGetValue("resource_type_ids", out var rtFilter) && rtFilter is Guid[] typeIds && typeIds.Length > 0)
            query = query.Where(x => x.Type != "resource" || (x.TypeId != null && typeIds.Contains(x.TypeId.Value)));

        if (filters.TryGetValue("journal_ids", out var journalFilter) && journalFilter is Guid[] journalIds && journalIds.Length > 0)
            query = query.Where(x => x.Type != "resource" || (x.JournalId != null && journalIds.Contains(x.JournalId.Value)));

        return query;
    }

    /// <summary>
    /// Resources matching the filters for the chat: newest publication first, undated last. Unlike GetLibraryAsync it
    /// limits to or excludes a set of items before taking the first ones, so a project's items can't fall outside the page
    /// </summary>
    public async Task<(LibraryItem[] Items, int TotalCount)> BrowseAsync(LibraryFilterOptions filterOptions, int limit, Guid[]? onlyIds = null, Guid[]? excludeIds = null, CancellationToken ct = default)
    {
        IQueryable<LibraryItem> query = ApplyFilters(db.LibraryItems, BuildFilters(filterOptions));

        // An empty onlyIds matches nothing, never everything
        if (onlyIds != null) query = query.Where(x => onlyIds.Contains(x.Id));
        if (excludeIds?.Length > 0) query = query.Where(x => !excludeIds.Contains(x.Id));

        int totalCount = await query.CountAsync(ct);
        LibraryItem[] items = await query
            .OrderBy(x => x.PublicationDate == null)
            .ThenByDescending(x => x.PublicationDate)
            .ThenBy(x => x.Name)
            .Take(limit)
            .ToArrayAsync(ct);

        return (items, totalCount);
    }

    /// <summary>
    /// How many active resources have each value of a facet, optionally only among the given resources.
    /// Values no resource has are left out
    /// </summary>
    public async Task<Dictionary<Guid, int>> CountFacetAsync(LibraryFacet facet, Guid[]? onlyIds = null, CancellationToken ct = default)
    {
        IQueryable<Resource> resources = db.Resources.Where(r => !r.Trashed);
        if (onlyIds != null) resources = resources.Where(r => onlyIds.Contains(r.Id));

        IQueryable<Guid> values = facet switch
        {
            LibraryFacet.Region => db.ResourceRegionRelations.Where(relation => resources.Any(r => r.Id == relation.ResourceId)).Select(relation => relation.RegionId),
            LibraryFacet.Journal => resources.Where(r => r.JournalId != null).Select(r => r.JournalId!.Value),
            _ => resources.Where(r => r.TypeId != null).Select(r => r.TypeId!.Value)
        };

        return await values.GroupBy(v => v).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, ct);
    }

    public async Task<Dictionary<Guid, string>> GetFacetNamesAsync(LibraryFacet facet, IEnumerable<Guid> ids, CancellationToken ct = default)
    {
        Guid[] wanted = [.. ids.Distinct()];

        return facet switch
        {
            LibraryFacet.Region => await db.Regions.Where(v => wanted.Contains(v.Id)).ToDictionaryAsync(v => v.Id, v => v.Name, ct),
            LibraryFacet.Journal => await db.Journals.Where(v => wanted.Contains(v.Id)).ToDictionaryAsync(v => v.Id, v => v.Name, ct),
            _ => await db.ResourceTypes.Where(v => wanted.Contains(v.Id)).ToDictionaryAsync(v => v.Id, v => v.Name, ct)
        };
    }

    /// <summary>
    /// The persons and organisations linked to the given resources, and how: as author, as helping produce it, or as
    /// what it's about ("subject"). Joined on the library view, so trashed persons and organisations are left out
    /// </summary>
    public async Task<List<ResourceLink>> GetResourceLinksAsync(Guid[] resourceIds, CancellationToken ct = default)
    {
        if (resourceIds.Length == 0) return [];

        var authors = await db.ResourceAuthorRelations
            .Where(r => resourceIds.Contains(r.ResourceId))
            .Join(db.LibraryItems, r => r.AuthorId, i => i.Id, (r, i) => new { r.ResourceId, i.Id, i.Name, i.Type })
            .ToListAsync(ct);
        var persons = await db.ResourceRelatedPersonRelations
            .Where(r => resourceIds.Contains(r.ResourceId))
            .Join(db.LibraryItems, r => r.PersonId, i => i.Id, (r, i) => new { r.ResourceId, i.Id, i.Name, i.Type, r.Role })
            .ToListAsync(ct);
        var organisations = await db.ResourceOrganisationRelations
            .Where(r => resourceIds.Contains(r.ResourceId))
            .Join(db.LibraryItems, r => r.OrganisationId, i => i.Id, (r, i) => new { r.ResourceId, i.Id, i.Name, i.Type, r.Role })
            .ToListAsync(ct);

        return [
            .. authors.Select(a => new ResourceLink(a.ResourceId, a.Id, a.Name, a.Type, LinkKind.Author)),
            .. persons.Concat(organisations).Select(l => new ResourceLink(l.ResourceId, l.Id, l.Name, l.Type,
                string.Equals(l.Role, "subject", StringComparison.OrdinalIgnoreCase) ? LinkKind.Subject : LinkKind.Production, l.Role))
        ];
    }

    /// <summary>
    /// Each person's occupation and the organisations the library links them to
    /// </summary>
    public async Task<Dictionary<Guid, PersonProfile>> GetPersonProfilesAsync(IEnumerable<Guid> personIds, CancellationToken ct = default)
    {
        Guid[] ids = [.. personIds.Distinct()];
        if (ids.Length == 0) return [];

        var occupations = await db.Persons.Where(p => ids.Contains(p.Id)).Select(p => new { p.Id, p.Occupation }).ToListAsync(ct);
        var memberships = await db.PersonOrganisationRelations
            .Where(r => ids.Contains(r.PersonId))
            .Join(db.LibraryItems, r => r.OrganisationId, i => i.Id, (r, i) => new { r.PersonId, i.Name })
            .ToListAsync(ct);

        return occupations.ToDictionary(p => p.Id, p => new PersonProfile(p.Occupation,
            [.. memberships.Where(m => m.PersonId == p.Id).Select(m => m.Name).Distinct().Order(StringComparer.OrdinalIgnoreCase)]));
    }

    /// <summary>
    /// The persons the library links to each organisation, with their role there
    /// </summary>
    public async Task<Dictionary<Guid, List<OrganisationMember>>> GetOrganisationMembersAsync(IEnumerable<Guid> organisationIds, CancellationToken ct = default)
    {
        Guid[] ids = [.. organisationIds.Distinct()];
        if (ids.Length == 0) return [];

        var members = await db.PersonOrganisationRelations
            .Where(r => ids.Contains(r.OrganisationId))
            .Join(db.LibraryItems, r => r.PersonId, i => i.Id, (r, i) => new { r.OrganisationId, i.Id, i.Name, r.Role })
            .ToListAsync(ct);

        return members.GroupBy(m => m.OrganisationId)
            .ToDictionary(g => g.Key, g => g.Select(m => new OrganisationMember(m.Id, m.Name, m.Role)).ToList());
    }

    private static Dictionary<string, object?> BuildFilters(LibraryFilterOptions? options)
    {
        DateTime? minDate = null;
        DateTime? maxDate = null;

        if (!string.IsNullOrEmpty(options?.PubdateMin) && DateTime.TryParse(options.PubdateMin, out var parsedMin))
            minDate = DateTime.SpecifyKind(parsedMin, DateTimeKind.Utc);

        if (!string.IsNullOrEmpty(options?.PubdateMax) && DateTime.TryParse(options.PubdateMax, out var parsedMax))
            maxDate = DateTime.SpecifyKind(parsedMax, DateTimeKind.Utc);

        return new()
        {
            { "type", options?.TypeFilter },
            { "pubdate_min", minDate },
            { "pubdate_max", maxDate },
            { "tag_ids", ParseGuids(options?.TagFilter) },
            { "tag_filter_mode", options?.TagFilterMode },
            { "region_ids", ParseGuids(options?.RegionFilter) },
            { "region_filter_mode", options?.RegionFilterMode },
            { "resource_type_ids", ParseGuids(options?.ResourceTypeFilter) },
            { "journal_ids", ParseGuids(options?.JournalFilter) },
        };
    }

    private IQueryable<LibraryItem> ApplyRelationFilter(IQueryable<LibraryItem> query, Dictionary<string, object?> filters, string idsKey, string modeKey, string relationType)
    {
        if (!filters.TryGetValue(idsKey, out var idsFilter) || idsFilter is not Guid[] ids || ids.Length == 0)
            return query;

        string filterMode = filters.TryGetValue(modeKey, out var mode) && mode is string modeStr ? modeStr : "any";

        if (filterMode.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            foreach (Guid id in ids)
            {
                if (relationType == "tag")
                    query = query.Where(x => x.Type != "resource" || db.ResourceTagRelations.Any(rt => rt.TagId == id && rt.ResourceId == x.Id));
                else if (relationType == "region")
                    query = query.Where(x => x.Type != "resource" || db.ResourceRegionRelations.Any(rr => rr.RegionId == id && rr.ResourceId == x.Id));
            }
        }
        else
        {
            if (relationType == "tag")
                query = query.Where(x => x.Type != "resource" || db.ResourceTagRelations.Any(rt => ids.Contains(rt.TagId) && rt.ResourceId == x.Id));
            else if (relationType == "region")
                query = query.Where(x => x.Type != "resource" || db.ResourceRegionRelations.Any(rr => ids.Contains(rr.RegionId) && rr.ResourceId == x.Id));
        }

        return query;
    }

    internal static IQueryable<LibraryItem> ApplySorting(IQueryable<LibraryItem> query, string? sortBy, string? sortDirection)
    {
        IOrderedQueryable<LibraryItem> ordered = (sortBy?.ToLower(), sortDirection?.ToLower()) switch
        {
            ("name", "desc") => query.OrderByDescending(x => x.Name),
            ("name", _) => query.OrderBy(x => x.Name),
            ("type", "desc") => query.OrderByDescending(x => x.Type),
            ("type", _) => query.OrderBy(x => x.Type),
            ("publicationdate", "desc") => query.OrderByDescending(x => x.PublicationDate),
            ("publicationdate", _) => query.OrderBy(x => x.PublicationDate),
            ("createdon", "desc") => query.OrderByDescending(x => x.CreatedOn),
            ("createdon", _) => query.OrderBy(x => x.CreatedOn),
            _ => query.OrderByDescending(x => x.CreatedOn)
        };

        // Unique tiebreaker
        return ordered.ThenBy(x => x.Id);
    }

    internal static Guid[] ParseGuids(string[]? strings)
    {
        if (strings == null || strings.Length == 0) return [];
        return strings
            .Where(s => Guid.TryParse(s, out _))
            .Select(Guid.Parse)
            .ToArray();
    }
}