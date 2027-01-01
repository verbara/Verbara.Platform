using Verbara.Platform.Audit;
using Verbara.Platform.Billing;
using Verbara.Platform.Core;
using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Storage.TestSupport;

/// <summary>Invoices and dunning records for the billing store contracts (tenant-delete-settles-billing).</summary>
/// <remarks>Linked into Verbara.Platform.Storage.Postgres.Tests.</remarks>
internal static class BillingRows
{
    public static readonly DateTimeOffset T0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    public static TenantId NewTenant() => new($"t-{Guid.NewGuid():N}");

    public static Invoice Invoice(
        TenantId tenant,
        InvoiceStatus status,
        PaymentStatus payment = PaymentStatus.Current,
        EntityId? id = null,
        decimal total = 7m,
        DateTimeOffset? dueDate = null,
        DateTimeOffset? periodStart = null) => new()
    {
        InvoiceId = id ?? EntityId.New(),
        TenantId = tenant,
        PeriodStart = periodStart ?? T0.AddMonths(-1),
        PeriodEnd = T0,
        Currency = "USD",
        LineItems =
        [
            new InvoiceLineItem
            {
                UsageType = UsageType.AiAnalysis,
                Description = "AI Analysis overage",
                Quantity = 1350m,
                UnitPrice = 0.02m,
                Amount = 7m,
                IncludedQuantity = 1000m,
                OverageQuantity = 350m,
            },
        ],
        Subtotal = total,
        Total = total,
        Status = status,
        GeneratedAt = T0,
        PaymentStatus = payment,
        IssuedAt = status is InvoiceStatus.Issued or InvoiceStatus.Paid ? T0.AddDays(1) : null,
        PaidAt = status == InvoiceStatus.Paid ? T0.AddDays(2) : null,
        DueDate = dueDate,
    };

    public static Tenant Tenant(TenantId id, TenantStatus status) => new()
    {
        TenantId = id.Value,
        Name = id.Value,
        Status = status,
        Type = TenantType.Customer,
        CreatedAt = T0,
        UpdatedAt = T0,
    };

    /// <summary>Settles the billing of a deleted tenant, with an audit entry that names only the target.</summary>
    public static Task SettleAsync(ITenantBillingSettlementWriter writer, TenantId tenant, DateTimeOffset at)
    {
        return writer.SettleAsync(
            tenant, writeOffIssued: true, at, closed => Entry(closed.InvoiceId), voided => Entry(voided.InvoiceId.Value), CancellationToken.None);

        AuditEntry Entry(string invoiceId) => new()
        {
            EntryId = EntityId.New(),
            TenantId = tenant,
            Action = "billing.settled",
            Category = "billing",
            Severity = "warning",
            ActorId = "u-admin",
            ActorType = "user",
            TargetId = invoiceId,
            TargetType = "invoice",
            OccurredAt = at,
        };
    }

    public static DunningRecord Record(
        TenantId tenant,
        EntityId invoiceId,
        TenantStatus stage = TenantStatus.Suspended,
        bool isActive = true,
        DateTimeOffset? resolvedAt = null,
        string? id = null) => new()
    {
        DunningId = id ?? Guid.NewGuid().ToString("N"),
        TenantId = tenant.Value,
        InvoiceId = invoiceId.Value,
        CurrentStage = stage,
        StartedAt = T0,
        EscalatedAt = T0.AddDays(3),
        ResolvedAt = resolvedAt,
        IsPaused = true,
        IsActive = isActive,
    };
}
