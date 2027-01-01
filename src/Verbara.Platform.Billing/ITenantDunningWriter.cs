using Verbara.Platform.Core;
using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Billing;

/// <summary>
/// Writes one step of a tenant's dunning as one unit: the record, the payment state of its invoice and the tenant's status
/// (<see cref="DunningTenantStatus"/>) persist together or not at all. Units of one tenant run one at a time, and each
/// decides on what is stored when its turn comes, not on what its caller read. A failure or a cancellation before the unit
/// is complete leaves every row as it was, so the caller may repeat it.
/// </summary>
/// <remarks>
/// Implementations: <c>PostgresTenantDunningWriter</c> (one transaction that holds the tenant's row, so a status written by
/// a tenant route waits for the unit and the unit for it) and <c>InMemoryTenantDunningWriter</c> (one gate, which a status
/// written by a tenant route does not take).
/// </remarks>
public interface ITenantDunningWriter
{
    /// <summary>
    /// Stores the first record of an overdue invoice and marks the invoice <see cref="PaymentStatus.Overdue"/>. Writes
    /// nothing when the invoice has a record, open or closed, or is not <see cref="InvoiceStatus.Issued"/>, or when the
    /// tenant is deleted or unknown.
    /// </summary>
    /// <param name="record">
    /// The new record. The unit sets its <see cref="DunningRecord.IsPaused"/>: true when the tenant has other open records
    /// and all of them are paused.
    /// </param>
    /// <param name="ct">Cancels the unit.</param>
    Task<DunningWriteResult> OpenAsync(DunningRecord record, CancellationToken ct);

    /// <summary>
    /// Moves a record from one stage to another. Writes nothing unless the record is open, unpaused and still at
    /// <paramref name="fromStage"/>, or when the tenant is deleted or unknown.
    /// </summary>
    /// <param name="tenantId">The record's tenant.</param>
    /// <param name="dunningId">The record.</param>
    /// <param name="fromStage">The stage the caller read.</param>
    /// <param name="toStage">The stage to store.</param>
    /// <param name="payment">The payment status of the record's invoice while it is issued, or null to leave it.</param>
    /// <param name="at">The time of the escalation.</param>
    /// <param name="ct">Cancels the unit.</param>
    Task<DunningWriteResult> MoveStageAsync(
        TenantId tenantId,
        string dunningId,
        TenantStatus fromStage,
        TenantStatus toStage,
        PaymentStatus? payment,
        DateTimeOffset at,
        CancellationToken ct);

    /// <summary>
    /// Marks an invoice paid and closes its open record. Paying again marks it paid again and changes no status. A void
    /// invoice stays void. For an unknown tenant it does the same and writes no status; for a deleted one it writes nothing.
    /// </summary>
    /// <param name="tenantId">The invoice's tenant.</param>
    /// <param name="invoiceId">The invoice. When it is not stored nothing is written.</param>
    /// <param name="paidAt">The time of the payment and of the record's resolution.</param>
    /// <param name="isPartnerCustomer">
    /// Whether a Partner bills this tenant: its other records then do not count, and closing one makes it
    /// <see cref="TenantStatus.Active"/>.
    /// </param>
    /// <param name="ct">Cancels the unit.</param>
    Task<DunningPaymentResult> PayAsync(
        TenantId tenantId, EntityId invoiceId, DateTimeOffset paidAt, bool isPartnerCustomer, CancellationToken ct);
}

/// <summary>What a dunning unit did.</summary>
public enum DunningWriteOutcome
{
    /// <summary>The unit was written.</summary>
    Applied,

    /// <summary>Nothing was written: what is stored no longer calls for it.</summary>
    NotDue,

    /// <summary>Nothing was written: the tenant is deleted.</summary>
    TenantDeleted,

    /// <summary>Nothing was written: no tenant is stored under the id.</summary>
    TenantUnknown,
}

/// <summary>
/// The outcome of a dunning unit and the tenant's status before and after it, read inside the unit. Both are null when no
/// tenant is stored under the id, and equal when the unit left the status as it was.
/// </summary>
public sealed record DunningWriteResult(DunningWriteOutcome Outcome, TenantStatus? StatusBefore, TenantStatus? StatusAfter);

/// <summary>
/// As <see cref="DunningWriteResult"/>, with the invoice's status and payment status before the payment; both are null when
/// nothing was written.
/// </summary>
public sealed record DunningPaymentResult(
    DunningWriteOutcome Outcome,
    TenantStatus? StatusBefore,
    TenantStatus? StatusAfter,
    InvoiceStatus? InvoiceStatusBefore,
    PaymentStatus? PaymentStatusBefore);
