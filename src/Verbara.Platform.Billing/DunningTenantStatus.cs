using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Billing;

/// <summary>
/// The one rule that turns a tenant's open dunning records into its status: the worst open stage decides, a paused record
/// is open, and a status set by hand is kept while the worst stage does not get worse. Both storage implementations call it.
/// </summary>
public static class DunningTenantStatus
{
    /// <summary>
    /// The statuses from light to worst. Written down because the numbers of <see cref="TenantStatus"/> do not follow
    /// this order. <see cref="TenantStatus.Deleted"/> has no place in it: dunning neither reads nor writes it.
    /// </summary>
    public static IReadOnlyList<TenantStatus> LightToWorst { get; } =
    [
        TenantStatus.Active, TenantStatus.Warning, TenantStatus.Degraded, TenantStatus.Suspended, TenantStatus.PendingDeletion,
    ];

    /// <summary>
    /// The status to store when one write takes a tenant's open records from <paramref name="openBefore"/> to
    /// <paramref name="openAfter"/>, or null to leave the stored one as it is.
    /// </summary>
    /// <param name="stored">The tenant's status before the write.</param>
    /// <param name="openBefore">The stage of each open record before the write, paused ones included.</param>
    /// <param name="openAfter">The stage of each open record after the write, paused ones included.</param>
    /// <exception cref="InvalidDataException">A stage has no place in <see cref="LightToWorst"/>.</exception>
    public static TenantStatus? Decide(
        TenantStatus stored, IReadOnlyCollection<TenantStatus> openBefore, IReadOnlyCollection<TenantStatus> openAfter)
    {
        ArgumentNullException.ThrowIfNull(openBefore);
        ArgumentNullException.ThrowIfNull(openAfter);

        if (stored == TenantStatus.Deleted)
            return null;

        var current = RankOf(stored);
        var before = WorstOf(openBefore);
        var after = WorstOf(openAfter);

        int decided;
        if (after == before)
            decided = current;
        else if (after > before)
            decided = Math.Max(current, after); // an opening or a move never makes the status lighter
        else if (after == 0)
            decided = after; // nothing overdue is left
        else if (current > before)
            decided = current; // worse than dunning put it: set by hand
        else
            decided = Math.Min(current, after); // a payment never makes the status worse

        return decided == current ? null : LightToWorst[decided];
    }

    /// <summary>
    /// Whether a record that opens beside <paramref name="open"/>, the tenant's other open records, starts paused: only when
    /// there is one and every one is paused.
    /// </summary>
    public static bool OpensPaused(IReadOnlyCollection<DunningRecord> open)
    {
        ArgumentNullException.ThrowIfNull(open);
        return open.Count > 0 && open.All(r => r.IsPaused);
    }

    private static int WorstOf(IReadOnlyCollection<TenantStatus> open) => open.Count == 0 ? 0 : open.Max(RankOf);

    private static int RankOf(TenantStatus status)
    {
        for (var rank = 0; rank < LightToWorst.Count; rank++)
        {
            if (LightToWorst[rank] == status)
                return rank;
        }

        throw new InvalidDataException($"Dunning has no severity for the tenant status '{status}'.");
    }
}
