using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Api.Tests.Conversations;
using Verbara.Platform.Audit;
using Verbara.Platform.Billing;
using Verbara.Platform.Core;
using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Api.Tests.Billing;

/// <summary>
/// tenant-delete-settles-billing (design D1, D3, D6) over a real, migrated Postgres: <c>DELETE</c> through the route
/// stores the closures and the entries the settlement service builds, and a settlement that cannot finish answers 500.
/// </summary>
public sealed class TenantDeleteBillingLiveDbTests(ConversationClockReconcileLiveDbTests.PostgresContainer postgres)
    : IClassFixture<ConversationClockReconcileLiveDbTests.PostgresContainer>
{
    private const string Partner = "reseller";
    private const string Tenant = "acme";
    private static readonly DateTimeOffset T0 = new(2026, 11, 1, 9, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeleteTenant_ShouldStoreTheClosuresAndTheirEntries_WhenBillingIsOpenOnPostgres(bool partnerCustomer)
    {
        var connectionString = await NewDatabaseAsync();
        using var factory = NewFactory(connectionString);
        using var client = PlatformAdminApiFactory.CreatePlatformAdminClient(factory);
        var (invoice, record) = await SeedAsync(factory.Services, partnerCustomer);
        var after = partnerCustomer ? "Overdue" : "WrittenOff";

        await DeleteAsync(client, HttpStatusCode.NoContent);

        var stored = await InvoiceAsync(factory.Services, invoice);
        stored.Status.Should().Be(InvoiceStatus.Void);
        stored.PaymentStatus.ToString().Should().Be(after);
        var closed = await RecordAsync(factory.Services, record);
        closed.IsActive.Should().BeFalse();
        closed.ResolvedAt.Should().NotBeNull();

        var entries = await EntriesAsync(factory.Services);
        entries.Select(e => e.Action).Should().BeEquivalentTo(
            BillingAuditEventTypes.InvoiceVoided, BillingAuditEventTypes.DunningClosed, "tenant.deleted");

        var voided = entries.Single(e => e.Action == BillingAuditEventTypes.InvoiceVoided);
        voided.TargetType.Should().Be("invoice");
        voided.TargetId.Should().Be(invoice.InvoiceId.Value);
        AssertJson(voided.Changes!.Before, """{"status":"Issued","paymentStatus":"Overdue"}""");
        AssertJson(voided.Changes.After, $$"""{"status":"Void","paymentStatus":"{{after}}"}""");
        var metadata = new Dictionary<string, string>
        {
            ["ip"] = "unknown",
            ["endpoint"] = $"/api/v1/management/tenants/{Tenant}",
            ["reason"] = "tenant_deleted",
        };
        if (partnerCustomer)
            metadata["partner_customer"] = "true";
        voided.Metadata.Should().BeEquivalentTo(metadata);

        var dunning = entries.Single(e => e.Action == BillingAuditEventTypes.DunningClosed);
        dunning.TargetType.Should().Be("tenant");
        dunning.TargetId.Should().Be(Tenant);
        AssertJson(dunning.Changes!.Before, """{"isActive":true,"currentStage":"Suspended"}""");
        AssertJson(dunning.Changes.After, """{"isActive":false,"currentStage":"Suspended"}""");
        metadata.Remove("partner_customer");
        metadata["dunning_id"] = record.DunningId;
        dunning.Metadata.Should().BeEquivalentTo(metadata);

        foreach (var entry in new[] { voided, dunning })
        {
            entry.Category.Should().Be("billing");
            entry.Severity.Should().Be("warning");
            entry.ActorType.Should().Be("user");
            entry.OccurredAt.Should().Be(closed.ResolvedAt!.Value);
        }
    }

    [Fact]
    public async Task DeleteTenant_ShouldAnswer500AndCloseNothing_WhenAStoredDunningStageIsUnknown()
    {
        var connectionString = await NewDatabaseAsync();
        using var factory = NewFactory(connectionString);
        using var client = PlatformAdminApiFactory.CreatePlatformAdminClient(factory);
        var (invoice, record) = await SeedAsync(factory.Services, partnerCustomer: false);
        await SetStageAsync(connectionString, "Frozen");

        await DeleteAsync(client, HttpStatusCode.InternalServerError);

        (await InvoiceAsync(factory.Services, invoice)).Should().BeEquivalentTo(invoice);
        (await EntriesAsync(factory.Services)).Should().BeEmpty();

        await SetStageAsync(connectionString, record.CurrentStage.ToString());
        (await RecordAsync(factory.Services, record)).IsActive.Should().BeTrue("nothing was closed");
        await DeleteAsync(client, HttpStatusCode.NoContent);
        (await RecordAsync(factory.Services, record)).IsActive.Should().BeFalse("deleting again settles it");
    }

    private async Task<string> NewDatabaseAsync()
    {
        var name = $"tdb_{Guid.NewGuid():N}";
        await using (var admin = NpgsqlDataSource.Create(postgres.ConnectionStringFor("postgres")))
        await using (var cmd = admin.CreateCommand($"CREATE DATABASE {name}"))
            await cmd.ExecuteNonQueryAsync();
        var connectionString = postgres.ConnectionStringFor(name);
        DatabaseMigrationService.ApplyMigrations(connectionString);
        return connectionString;
    }

    private static WebApplicationFactory<Program> NewFactory(string connectionString) =>
        new PlatformAdminApiFactory().WithWebHostBuilder(b => b.UseSetting("ConnectionStrings:Postgres", connectionString));

    private static async Task<(Invoice Invoice, DunningRecord Record)> SeedAsync(IServiceProvider services, bool partnerCustomer)
    {
        var tenants = services.GetRequiredService<ITenantStore>();
        if (partnerCustomer)
            await tenants.UpsertAsync(NewTenant(Partner, TenantType.Partner, PlatformAdminApiFactory.HostTenantId));
        await tenants.UpsertAsync(NewTenant(
            Tenant, TenantType.Customer, partnerCustomer ? Partner : PlatformAdminApiFactory.HostTenantId));

        var invoice = new Invoice
        {
            InvoiceId = EntityId.New(),
            TenantId = new TenantId(Tenant),
            PeriodStart = T0.AddMonths(-1),
            PeriodEnd = T0,
            Currency = "USD",
            LineItems = [],
            Subtotal = 7m,
            Total = 7m,
            Status = InvoiceStatus.Issued,
            GeneratedAt = T0,
            IssuedAt = T0.AddDays(1),
            PaymentStatus = PaymentStatus.Overdue,
            DueDate = T0.AddDays(31),
        };
        await services.GetRequiredService<IInvoiceStore>().SaveAsync(invoice, CancellationToken.None);
        var record = new DunningRecord
        {
            DunningId = Guid.NewGuid().ToString("N"),
            TenantId = Tenant,
            InvoiceId = invoice.InvoiceId.Value,
            CurrentStage = TenantStatus.Suspended,
            StartedAt = T0,
            IsActive = true,
        };
        await services.GetRequiredService<IDunningStore>().UpsertAsync(record);
        return (invoice, record);
    }

    private static Tenant NewTenant(string id, TenantType type, string parent) => new()
    {
        TenantId = id,
        Name = id,
        Status = TenantStatus.Active,
        Type = type,
        ParentTenantId = parent,
        CreatedAt = T0,
        UpdatedAt = T0,
    };

    private static async Task SetStageAsync(string connectionString, string stage)
    {
        await using var db = NpgsqlDataSource.Create(connectionString);
        await using var cmd = db.CreateCommand("UPDATE dunning_records SET current_stage = @Stage");
        cmd.Parameters.Add(new NpgsqlParameter("Stage", stage));
        (await cmd.ExecuteNonQueryAsync()).Should().Be(1);
    }

    private static async Task DeleteAsync(HttpClient client, HttpStatusCode expected)
    {
        using var response = await client.DeleteAsync(new Uri($"/api/v1/management/tenants/{Tenant}", UriKind.Relative));
        response.StatusCode.Should().Be(expected, await response.Content.ReadAsStringAsync());
    }

    private static async Task<Invoice> InvoiceAsync(IServiceProvider services, Invoice seeded) =>
        (await services.GetRequiredService<IInvoiceStore>().GetByIdAsync(seeded.TenantId, seeded.InvoiceId, CancellationToken.None))!;

    private static async Task<DunningRecord> RecordAsync(IServiceProvider services, DunningRecord seeded) =>
        (await services.GetRequiredService<IDunningStore>().GetByInvoiceAsync(seeded.InvoiceId))!;

    private static async Task<IReadOnlyList<AuditEntry>> EntriesAsync(IServiceProvider services) =>
        (await services.GetRequiredService<IAuditStore>().SearchAsync(new TenantId(Tenant), new AuditQuery(), CancellationToken.None)).Items;

    // jsonb does not keep the text as written, so the values are compared, not the text.
    private static void AssertJson(JsonElement? actual, string expected) =>
        JsonNode.DeepEquals(JsonNode.Parse(actual!.Value.GetRawText()), JsonNode.Parse(expected))
            .Should().BeTrue($"expected {expected}, got {actual.Value.GetRawText()}");
}
