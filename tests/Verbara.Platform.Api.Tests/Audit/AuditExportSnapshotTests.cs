using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Verbara.Platform.Audit;
using Verbara.Platform.Core;
using Xunit;

namespace Verbara.Platform.Api.Tests.Audit;

/// <summary>
/// openspec <c>tenants-read-their-own-audit</c>, task 1.1 (design D10): the audit export carries every event the
/// query counts, an event with a before/after snapshot included, as one closed JSON array with no byte-order mark;
/// and an export with no matching event is still a 200 (spec <c>tenant-audit-access</c> "The audit export SHALL fail
/// visibly"). Run as the host administrator, so a failure here is the export's, never the gate's.
/// </summary>
public sealed class AuditExportSnapshotTests : IClassFixture<PlatformAdminApiFactory>
{
    private readonly PlatformAdminApiFactory _factory;
    private readonly HttpClient _client;

    public AuditExportSnapshotTests(PlatformAdminApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreatePlatformAdminClient();
    }

    [Fact]
    public async Task Export_ShouldStreamEveryRowAndCloseTheArray_WhenARowCarriesASnapshot()
    {
        var prefix = NewPrefix();
        using var snapshot = JsonDocument.Parse("""{"name":"after-value","enabled":true}""");
        var ids = new[]
        {
            await SeedAsync(prefix + "one", changes: null),
            await SeedAsync(prefix + "two", changes: new AuditChanges(null, snapshot.RootElement.Clone())),
            await SeedAsync(prefix + "three", changes: null),
        };

        using var response = await _client.GetAsync($"/api/v1/admin/audit/export?format=json&actionPrefix={prefix}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        bytes.Should().NotBeEmpty();
        bytes[0].Should().Be((byte)'[', because: "the body is one JSON array with no byte-order mark before it");
        var rows = AuditBodies.ArrayOf(Encoding.UTF8.GetString(bytes));
        rows.Should().HaveCount(3);
        rows.Select(r => AuditBodies.StringOf(r, "entryId")).Should().BeEquivalentTo(ids);
        var withSnapshot = rows.Single(r => AuditBodies.StringOf(r, "entryId") == ids[1]);
        AuditBodies.TryMember(withSnapshot, "after", out var after).Should().BeTrue();
        AuditBodies.StringOf(after, "name").Should().Be("after-value");
        rows.Count.Should().Be(await TotalCountAsync(prefix), because: "the export carries every event the query counts");
    }

    [Fact]
    public async Task Export_ShouldWriteTheSnapshotAsText_WhenItsTypeHasNoMetadata()
    {
        var prefix = NewPrefix();
        var snapshot = new SnapshotWithoutMetadata("text-after", 2);
        var id = await SeedAsync(prefix + "no-metadata", changes: new AuditChanges(null, snapshot));

        using var response = await _client.GetAsync($"/api/v1/admin/audit/export?format=json&actionPrefix={prefix}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var rows = AuditBodies.ArrayOf(await response.Content.ReadAsStringAsync());
        var row = rows.Should().ContainSingle().Subject;
        AuditBodies.StringOf(row, "entryId").Should().Be(id);
        var after = AuditBodies.Member(row, "after");
        after.ValueKind.Should().Be(JsonValueKind.String,
            because: "a snapshot whose type has no serializer metadata is written as its text, never fails the export");
        after.GetString().Should().Be(snapshot.ToString());
    }

    [Fact]
    public async Task Export_ShouldStreamEveryRow_WhenFormatCsvAndARowCarriesASnapshot()
    {
        var prefix = NewPrefix();
        using var snapshot = JsonDocument.Parse("""{"name":"after-value"}""");
        var ids = new[]
        {
            await SeedAsync(prefix + "one", changes: null),
            await SeedAsync(prefix + "two", changes: new AuditChanges(null, snapshot.RootElement.Clone())),
            await SeedAsync(prefix + "three", changes: null),
        };

        using var response = await _client.GetAsync($"/api/v1/admin/audit/export?format=csv&actionPrefix={prefix}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var text = await response.Content.ReadAsStringAsync();
        var rows = AuditBodies.CsvDataRows(text);
        rows.Should().HaveCount(3);
        rows.Should().OnlyContain(r => r.Split(',').Length == 12, because: "the CSV keeps its twelve columns");
        AuditBodies.CsvEntryIds(text).Should().BeEquivalentTo(ids);
    }

    [Fact]
    public async Task Export_ShouldAnswerAnEmptyArray_WhenNoEventMatchesAndFormatJson()
    {
        using var response = await _client.GetAsync($"/api/v1/admin/audit/export?format=json&actionPrefix={NewPrefix()}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Be("[]");
    }

    [Fact]
    public async Task Export_ShouldAnswerTheHeaderAlone_WhenNoEventMatchesAndFormatCsv()
    {
        using var response = await _client.GetAsync($"/api/v1/admin/audit/export?format=csv&actionPrefix={NewPrefix()}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var lines = (await response.Content.ReadAsStringAsync())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        lines.Should().ContainSingle().Which.Should().StartWith("entryId,occurredAt,action");
    }

    private static string NewPrefix() => $"snap{Guid.NewGuid():N}.";

    private async Task<string> SeedAsync(string action, AuditChanges? changes)
    {
        var entryId = EntityId.New();
        using var scope = _factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IAuditStore>().SaveAsync(new AuditEntry
        {
            EntryId = entryId,
            TenantId = new TenantId(PlatformAdminApiFactory.HostTenantId),
            Action = action,
            Category = "admin",
            Severity = "info",
            ActorId = "snapshot-actor",
            ActorType = "user",
            Changes = changes,
            OccurredAt = DateTimeOffset.UtcNow,
        }, CancellationToken.None);
        return entryId.Value;
    }

    private async Task<int> TotalCountAsync(string prefix)
    {
        using var response = await _client.GetAsync($"/api/v1/admin/audit/events?actionPrefix={prefix}&pageSize=500");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return AuditBodies.Member(doc.RootElement, "totalCount").GetInt32();
    }

    /// <summary>A snapshot type the export's serializer context has no metadata for.</summary>
    private sealed record SnapshotWithoutMetadata(string Name, int Count);
}
