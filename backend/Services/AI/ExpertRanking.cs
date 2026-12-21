using KnowledgeBank.Models;

namespace KnowledgeBank.Services.AI;

/// <summary>
/// Ranks the persons and organisations linked to the resources a topic search found, for find_experts. Each relevant
/// resource they're linked to adds its relevance times a recency factor, so recent work counts more but strong older
/// work still counts. A person whose own profile matches the topic adds that match. The reasons shown for each
/// candidate come from the same data, so the model can explain a suggestion and the user can check it.
/// </summary>
public static class ExpertRanking
{
    // TODO: placeholders until calibration
    public const double HalfLifeYears = 5;
    public const double RecencyFloor = 0.5;
    public const double UndatedRecency = 0.75;

    public record Hit(Guid ResourceId, string Title, float Relevance, DateTime? PublicationDate);

    public record Candidate(Guid Id, string Name, string Type, double Score, List<(Hit Hit, ResourceLink Link)> Work, float? ProfileMatch);

    /// <summary>1 for work published now, halving every <see cref="HalfLifeYears"/> down to the floor</summary>
    public static double Recency(DateTime? published, DateTime now)
        => published is DateTime date
            ? Math.Clamp(Math.Pow(0.5, (now - date).TotalDays / 365.25 / HalfLifeYears), RecencyFloor, 1)
            : UndatedRecency;

    /// <summary>The candidates behind the given links and profile matches, best first. A resource linked to a candidate twice counts once</summary>
    public static List<Candidate> Rank(IReadOnlyList<Hit> hits, IEnumerable<ResourceLink> links, DateTime now,
        IReadOnlyDictionary<Guid, (string Name, float Score)>? profileMatches = null)
    {
        profileMatches ??= new Dictionary<Guid, (string Name, float Score)>();
        Dictionary<Guid, Hit> hitById = hits.ToDictionary(h => h.ResourceId);

        Dictionary<Guid, List<(Hit Hit, ResourceLink Link)>> work = links
            .Where(l => hitById.ContainsKey(l.ResourceId))
            .GroupBy(l => l.ItemId)
            .ToDictionary(g => g.Key, g => g.Select(l => (hitById[l.ResourceId], l)).ToList());

        return [.. work.Keys.Union(profileMatches.Keys)
            .Select(id => {
                List<(Hit Hit, ResourceLink Link)> items = work.GetValueOrDefault(id) ?? [];
                float? profile = profileMatches.TryGetValue(id, out var match) ? match.Score : null;
                double score = items.Select(w => w.Hit).DistinctBy(h => h.ResourceId).Sum(h => h.Relevance * Recency(h.PublicationDate, now)) + (profile ?? 0);
                (string name, string type) = items.Count > 0 ? (items[0].Link.ItemName, items[0].Link.ItemType) : (match.Name, "person");
                return new Candidate(id, name, type, score, items, profile);
            })
            .OrderByDescending(c => c.Score)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>Why a candidate ranks where it does, e.g. "3 relevant resources (most recent 2025) · author of 2, contributed to 1 · profile matches the topic"</summary>
    public static string Reasons(Candidate candidate)
    {
        List<string> parts = [];
        Hit[] resources = [.. candidate.Work.Select(w => w.Hit).DistinctBy(h => h.ResourceId)];

        if (resources.Length > 0)
        {
            string count = resources.Length == 1 ? "1 relevant resource" : $"{resources.Length} relevant resources";
            parts.Add(resources.Max(h => h.PublicationDate?.Year) is int latest ? $"{count} (most recent {latest})" : $"{count} (undated)");
            parts.Add(string.Join(", ", candidate.Work
                .GroupBy(w => Describe(w.Link))
                .Select(g => (Label: g.Key, Count: g.Select(w => w.Hit.ResourceId).Distinct().Count()))
                .OrderByDescending(g => g.Count)
                .Select(g => $"{g.Label} {g.Count}")));
        }

        if (candidate.ProfileMatch != null) parts.Add("profile matches the topic");
        return string.Join(" · ", parts);
    }

    /// <summary>The candidate's most relevant and recent resources</summary>
    public static IEnumerable<Hit> TopWork(Candidate candidate, int count, DateTime now)
        => candidate.Work.Select(w => w.Hit).DistinctBy(h => h.ResourceId)
            .OrderByDescending(h => h.Relevance * Recency(h.PublicationDate, now))
            .Take(count);

    private static string Describe(ResourceLink link) => link.Kind switch
    {
        LinkKind.Author => "author of",
        LinkKind.Subject => "subject of",
        // Older relations can hold a free role like "editor"; "production" itself says nothing more than contributing
        _ => link.Role is { Length: > 0 } role && !role.Equals("production", StringComparison.OrdinalIgnoreCase) ? $"{role} of" : "contributed to"
    };
}