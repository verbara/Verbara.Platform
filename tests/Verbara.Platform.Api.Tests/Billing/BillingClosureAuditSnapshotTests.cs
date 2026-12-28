using FluentAssertions;
using Verbara.Platform.Api.Endpoints;
using Verbara.Platform.Api.Serialization;
using Verbara.Platform.Audit;
using Xunit;

namespace Verbara.Platform.Api.Tests.Billing;

/// <summary>
/// tenant-delete-settles-billing task 1.5 (design D6): the snapshots of the two closures, through the source-generated
/// context the Native AOT image serializes with, and their action names.
/// </summary>
public sealed class BillingClosureAuditSnapshotTests
{
    [Fact]
    public void InvoiceVoided_ShouldRecordStatusAndPaymentStatus_WhenAnInvoiceIsVoided()
    {
        var changes = AuditChanges.Of(
            new InvoiceAudit(Status: "Issued", PaymentStatus: "Overdue"),
            new InvoiceAudit(Status: "Void", PaymentStatus: "WrittenOff"),
            ApiJsonContext.Default.InvoiceAudit);

        BillingAuditEventTypes.InvoiceVoided.Should().Be("billing.invoice.voided");
        changes.Before!.Value.GetRawText().Should().Be("""{"status":"Issued","paymentStatus":"Overdue"}""");
        changes.After!.Value.GetRawText().Should().Be("""{"status":"Void","paymentStatus":"WrittenOff"}""");
    }

    [Fact]
    public void DunningClosed_ShouldRecordActiveFlagAndStage_WhenARecordIsClosed()
    {
        var changes = AuditChanges.Of(
            new DunningCloseAudit(IsActive: true, CurrentStage: "Suspended"),
            new DunningCloseAudit(IsActive: false, CurrentStage: "Suspended"),
            ApiJsonContext.Default.DunningCloseAudit);

        BillingAuditEventTypes.DunningClosed.Should().Be("billing.dunning.closed");
        changes.Before!.Value.GetRawText().Should().Be("""{"isActive":true,"currentStage":"Suspended"}""");
        changes.After!.Value.GetRawText().Should().Be("""{"isActive":false,"currentStage":"Suspended"}""");
    }
}
