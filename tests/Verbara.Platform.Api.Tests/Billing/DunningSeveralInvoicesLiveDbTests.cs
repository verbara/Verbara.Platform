using System.Net;
using System.Text.Json;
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
/// dunning-routes-with-several-overdue-invoices over a real, migrated Postgres: the sweep opens one dunning record per
/// overdue invoice, so the dunning routes and the settings view answer for a tenant that has two.
/// </summary>
public sealed class DunningSeveralInvoicesLiveDbTests(ConversationClockReconcileLiveDbTests.PostgresContainer postgres)
    : IClassFixture<ConversationClockReconcileLiveDbTests.PostgresContainer>
{
    private const string Tenant = "acme";
    private const string Other = "globex";

    [Fact]
    public async Task GetDunning_ShouldAnswerTheOldestUnpausedRecord_WhenTwoInvoicesAreOverdue()
    {
        using var factory = await NewFactoryAsync();
        using var client = PlatformAdminApiFactory.CreatePlatformAdminClient(factory);
        await SeedAsync(factory.Services, Tenant, "newer", daysAgo: 1);
        await SeedAsync(factory.Services, Tenant, "older", daysAgo: 3);
        await SeedAsync(factory.Services, Tenant, "oldest-but-paused", daysAgo: 5, isPaused: true);

        var body = await SendAsync(client, HttpMethod.Get, "/dunning");

        body.GetProperty("dunningId").GetString().Should().Be("older");
        body.GetProperty("isPaused").GetBoolean().Should().BeFalse("one of the tenant's records is still running");
    }

    [Fact]
    public async Task TenantSettings_ShouldAnswer200WithTheSameRecord_WhenTwoInvoicesAreOverdue()
    {
        using var factory = await NewFactoryAsync();
        using var client = PlatformAdminApiFactory.CreatePlatformAdminClient(factory);
        await SeedAsync(factory.Services, Tenant, "newer", daysAgo: 1);
        await SeedAsync(factory.Services, Tenant, "older", daysAgo: 3);

        var body = await SendAsync(client, HttpMethod.Get, "/settings");

        body.GetProperty("dunning").GetProperty("invoiceId").GetString().Should().Be("invoice-older");
    }

    [Fact]
    public async Task PauseDunning_ShouldPauseEveryActiveRecordOfTheTenant_WhenTwoInvoicesAreOverdue()
    {
        using var factory = await NewFactoryAsync();
        using var client = PlatformAdminApiFactory.CreatePlatformAdminClient(factory);
        await SeedAsync(factory.Services, Tenant, "newer", daysAgo: 1);
        await SeedAsync(factory.Services, Tenant, "older", daysAgo: 3, isPaused: true);
        await SeedAsync(factory.Services, Tenant, "closed", daysAgo: 9, isActive: false);
        await SeedAsync(factory.Services, Other, "other", daysAgo: 2);

        var body = await SendAsync(client, HttpMethod.Post, "/dunning/pause");

        body.GetProperty("isPaused").GetBoolean().Should().BeTrue();
        body.GetProperty("dunningId").GetString().Should().Be("older");
        (await PausedAsync(factory.Services, "newer")).Should().BeTrue("an unpaused record would go on to suspend the tenant");
        (await PausedAsync(factory.Services, "older")).Should().BeTrue();
        (await PausedAsync(factory.Services, "closed")).Should().BeFalse("a closed record keeps its history");
        (await PausedAsync(factory.Services, "other")).Should().BeFalse("another tenant's record is not touched");
        await ShouldAuditAsync(factory.Services, BillingAuditEventTypes.DunningPaused, ("newer", false, true), ("older", true, true));
    }

    [Fact]
    public async Task PauseDunning_ShouldUnpauseEveryRecord_WhenAllOfThemWerePaused()
    {
        using var factory = await NewFactoryAsync();
        using var client = PlatformAdminApiFactory.CreatePlatformAdminClient(factory);
        await SeedAsync(factory.Services, Tenant, "newer", daysAgo: 1, isPaused: true);
        await SeedAsync(factory.Services, Tenant, "older", daysAgo: 3, isPaused: true);

        var body = await SendAsync(client, HttpMethod.Post, "/dunning/pause");

        body.GetProperty("isPaused").GetBoolean().Should().BeFalse("the route is a toggle");
        (await PausedAsync(factory.Services, "newer")).Should().BeFalse();
        (await PausedAsync(factory.Services, "older")).Should().BeFalse();
    }

    [Fact]
    public async Task ResumeDunning_ShouldResumeEveryActiveRecordOfTheTenant_WhenTwoInvoicesAreOverdue()
    {
        using var factory = await NewFactoryAsync();
        using var client = PlatformAdminApiFactory.CreatePlatformAdminClient(factory);
        await SeedAsync(factory.Services, Tenant, "newer", daysAgo: 1, isPaused: true);
        await SeedAsync(factory.Services, Tenant, "older", daysAgo: 3, isPaused: true);

        var body = await SendAsync(client, HttpMethod.Post, "/dunning/resume");

        body.GetProperty("isPaused").GetBoolean().Should().BeFalse();
        (await PausedAsync(factory.Services, "newer")).Should().BeFalse();
        (await PausedAsync(factory.Services, "older")).Should().BeFalse();
        await ShouldAuditAsync(factory.Services, BillingAuditEventTypes.DunningResumed, ("newer", true, false), ("older", true, false));
    }

    private async Task<WebApplicationFactory<Program>> NewFactoryAsync()
    {
        var name = $"dsi_{Guid.NewGuid():N}";
        await using (var admin = NpgsqlDataSource.Create(postgres.ConnectionStringFor("postgres")))
        await using (var cmd = admin.CreateCommand($"CREATE DATABASE {name}"))
            await cmd.ExecuteNonQueryAsync();
        var connectionString = postgres.ConnectionStringFor(name);
        DatabaseMigrationService.ApplyMigrations(connectionString);
        var factory = new PlatformAdminApiFactory()
            .WithWebHostBuilder(b => b.UseSetting("ConnectionStrings:Postgres", connectionString));
        foreach (var id in new[] { Tenant, Other })
        {
            await factory.Services.GetRequiredService<ITenantStore>().UpsertAsync(new Tenant
            {
                TenantId = id,
                Name = id,
                Status = TenantStatus.Active,
                Type = TenantType.Customer,
                ParentTenantId = PlatformAdminApiFactory.HostTenantId,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
        }

        return factory;
    }

    // Started less than the Degraded threshold ago: the host's own sweep has nothing to escalate.
    private static Task SeedAsync(
        IServiceProvider services, string tenant, string id, int daysAgo, bool isPaused = false, bool isActive = true) =>
        services.GetRequiredService<IDunningStore>().UpsertAsync(new DunningRecord
        {
            DunningId = id,
            TenantId = tenant,
            InvoiceId = $"invoice-{id}",
            CurrentStage = TenantStatus.Warning,
            StartedAt = DateTimeOffset.UtcNow.AddDays(-daysAgo),
            IsPaused = isPaused,
            IsActive = isActive,
        });

    private static async Task<JsonElement> SendAsync(HttpClient client, HttpMethod method, string route)
    {
        using var request = new HttpRequestMessage(method, new Uri($"/api/v1/management/tenants/{Tenant}{route}", UriKind.Relative));
        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task<bool> PausedAsync(IServiceProvider services, string id) =>
        (await services.GetRequiredService<IDunningStore>().GetByInvoiceAsync($"invoice-{id}"))!.IsPaused;

    private static async Task ShouldAuditAsync(
        IServiceProvider services, string action, params (string DunningId, bool Before, bool After)[] expected)
    {
        var entries = await services.GetRequiredService<IAuditStore>().SearchAsync(
            new TenantId(Tenant), new AuditQuery(Action: action, Page: 1, PageSize: 50), CancellationToken.None);
        entries.Items.Select(e => (
                e.Metadata!["dunning_id"],
                e.Changes!.Before!.Value.GetProperty("isPaused").GetBoolean(),
                e.Changes.After!.Value.GetProperty("isPaused").GetBoolean()))
            .Should().BeEquivalentTo(expected);
    }
}
