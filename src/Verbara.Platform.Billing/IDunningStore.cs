namespace Verbara.Platform.Billing;

public interface IDunningStore
{
    /// <summary>
    /// The tenant's leading active record, or null. A tenant has one active record per overdue invoice: an unpaused one
    /// leads a paused one, then the oldest start, then the id, so the answer is paused only when all of them are.
    /// </summary>
    Task<DunningRecord?> GetActiveAsync(string tenantId, CancellationToken ct = default);

    Task<DunningRecord?> GetByInvoiceAsync(string invoiceId, CancellationToken ct = default);
    Task<IReadOnlyList<DunningRecord>> ListActiveAsync(CancellationToken ct = default);
    Task UpsertAsync(DunningRecord record, CancellationToken ct = default);

    /// <summary>
    /// Pauses or resumes every active record of the tenant, one write per record that touches only the flag, and returns
    /// each as it is now with the flag it had, oldest start first, then by id. Empty when the tenant has no active record.
    /// </summary>
    Task<IReadOnlyList<DunningPauseChange>> SetPausedAsync(string tenantId, bool isPaused, CancellationToken ct = default);
}
