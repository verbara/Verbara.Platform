using Verbara.Platform.Core;

namespace Verbara.Platform.Api.Endpoints.Shared;

/// <summary>
/// The search, clamping and paging the name lists share: the transfer-target pickers (agent-console-contract-debt C5)
/// and the agent roster (supervisors-read-the-agent-roster, design D2). Each reads its whole set, filters and sorts it,
/// and cuts the page here, so the routes answer the same query the same way.
/// </summary>
internal static class NameListPaging
{
    /// <summary>The largest page a caller gets; a larger <c>pageSize</c> reads as this.</summary>
    public const int MaxPageSize = 200;

    /// <summary>A case-insensitive substring of <paramref name="name"/>; no search matches every name.</summary>
    public static bool MatchesSearch(string name, string? search) =>
        search is null || name.Contains(search, StringComparison.OrdinalIgnoreCase);

    /// <summary>Clamps the paging, never refuses it, and cuts the page out of the sorted set.</summary>
    public static PagedResult<T> Page<T>(List<T> matching, int page, int pageSize)
    {
        var clampedPage = Math.Max(page, 1);
        var clampedSize = Math.Clamp(pageSize, 1, MaxPageSize);

        // In long: a page near int.MaxValue would wrap to a negative skip, which answers the first page.
        var skip = (clampedPage - 1L) * clampedSize;
        IReadOnlyList<T> items = skip >= matching.Count ? [] : matching.Skip((int)skip).Take(clampedSize).ToList();
        return new PagedResult<T>(items, matching.Count, clampedPage, clampedSize);
    }
}
