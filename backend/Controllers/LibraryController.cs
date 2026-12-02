using System.Diagnostics;
using KnowledgeBank.Data;
using KnowledgeBank.Models;
using KnowledgeBank.Services.Background;
using KnowledgeBank.Services.Domain;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Swashbuckle.AspNetCore.Annotations;

namespace KnowledgeBank.Controllers;

[Route("library")]
[Authorize]
public class LibraryController(LibraryService libraryService, UsageMetrics usageMetrics, ProjectService projectService) : AppControllerBase
{
    [HttpPost]
    [SwaggerOperation(Summary = "Browse or search the library with filters and pagination")]
    [SwaggerResponse(200, "Library result")]
    public async Task<IActionResult> Browse([FromBody] LibraryRequest request)
        => Ok(await libraryService.GetLibraryAsync(request));

    [HttpPost("search-content")]
    [SwaggerOperation(Summary = "Search the library with content-aware chunk matching and snippets")]
    [SwaggerResponse(200, "Search results with matched content snippets")]
    public async Task<IActionResult> SearchContent([FromBody]LibraryContentSearchRequest request)
    {
        Stopwatch stopwatch = Stopwatch.StartNew();
        List<LibraryItemWithChunks> results = await libraryService.SearchContentAsync(request.Search, request.PageSize, excludeIds: request.ExcludeIds);

        // Loading more results re-sends the search with the shown items excluded; only the first page counts as a search
        if (request.ExcludeIds is not { Length: > 0 })
        {
            usageMetrics.Record("search.content", duration: stopwatch.Elapsed);
            if (results.Count == 0) usageMetrics.Record("search.zero_results");
        }

        var items = results.Select(r => new
        {
            r.Item.Id,
            r.Item.Name,
            r.Item.Description,
            r.Item.Type,
            r.Item.FileType,
            r.Item.SourceUrl,
            r.Item.CreatedOn,
            r.Item.PublicationDate,
            r.Item.PublicationDatePrecision,
            Chunks = r.MatchedChunks.Select(c => c.Text).ToList()
        });

        return Ok(new { items, hasMore = results.Count == request.PageSize });
    }

    [HttpPost("items")]
    [SwaggerOperation(Summary = "Get library items by IDs", Description = "With includeAuthors and a projectId, each item also says whether it's in that project or one of its folders")]
    [SwaggerResponse(200, "Library items")]
    public async Task<IActionResult> GetItemsByIds([FromBody] Guid[] ids, [FromQuery] bool includeAuthors = false, [FromQuery] Guid? projectId = null)
    {
        LibraryItem[] items = await libraryService.GetLibraryItemsByIdsAsync(ids);
        if (!includeAuthors) return Ok(items);

        Guid[] resourceIds = [.. items.Where(i => i.Type == "resource").Select(i => i.Id)];
        Dictionary<Guid, List<RelationItemDto>> authorsByResource = await libraryService.GetAuthorNamesForResourcesAsync(resourceIds);
        HashSet<Guid>? projectItems = projectId is Guid pid ? new HashSet<Guid>(await projectService.GetTreeItemIdsAsync(pid)) : null;

        var result = items.Select(i => new
        {
            i.Id,
            i.Name,
            i.Description,
            i.PublicationDate,
            i.PublicationDatePrecision,
            i.Type,
            i.FileType,
            i.SourceUrl,
            i.CreatedOn,
            Authors = authorsByResource.TryGetValue(i.Id, out List<RelationItemDto>? authors) ? authors : null,
            InProject = projectItems?.Contains(i.Id)
        });

        return Ok(result);
    }

    [HttpGet("trash")]
    [SwaggerOperation(Summary = "Get all trashed items")]
    [SwaggerResponse(200, "List of trash items")]
    public async Task<IActionResult> Trash()
        => Ok(await libraryService.GetTrashItemsAsync());

    [HttpGet("supported-extensions")]
    [SwaggerOperation(Summary = "Get a list of supported extensions")]
    [SwaggerResponse(200, "List of supported file extensions")]
    public IActionResult SupportedExtensions()
        => Ok(Filetype.SupportedExtensions);
}