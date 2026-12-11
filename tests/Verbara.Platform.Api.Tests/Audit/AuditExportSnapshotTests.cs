using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Verbara.Platform.Api.Serialization;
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

    // An earlier version stored a snapshot as the text of a runtime object: a JSON string in the column, which the
    // store reads back as a String element (design D12 rule 5, spec "A snapshot stored as text SHALL still be read
    // and exported"). This is the text run 2026-12-11-3f1536a9 read from v2.44.0.
    private const string EarlierText = "{ TenantId = tenant-a, Name = TENANT-A, Type = Customer }";

    [Fact]
    public async Task Export_ShouldWriteAnEarlierTextSnapshotAsThatString_WhenAStructuredOneIsNextToIt()
    {
        var prefix = NewPrefix();
        var targetId = $"snapshot-target-{Guid.NewGuid():N}";
        var earlier = await SeedAsync(
            prefix + "earlier", changes: new AuditChanges(null, StringElement(EarlierText)), targetId: targetId);
        using var structured = JsonDocument.Parse("""{"tenantId":"tenant-a","name":"TENANT-A","type":"Customer"}""");
        var later = await SeedAsync(
            prefix + "later", changes: new AuditChanges(null, structured.RootElement.Clone()), targetId: targetId);

        using var response = await _client.GetAsync($"/api/v1/admin/audit/export?format=json&actionPrefix={prefix}");
        using var query = await _client.GetAsync($"/api/v1/admin/audit/events?actionPrefix={prefix}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var rows = AuditBodies.ArrayOf(await response.Content.ReadAsStringAsync());
        rows.Should().HaveCount(2);
        foreach (var source in new[] { rows, await AuditBodies.ItemsAsync(query) })
        {
            ShouldServeBothSnapshots(
                AuditBodies.Member(source.Single(r => AuditBodies.StringOf(r, "entryId") == earlier), "after"),
                AuditBodies.Member(source.Single(r => AuditBodies.StringOf(r, "entryId") == later), "after"));
        }

        // The legacy routes serve the whole entry, its snapshots under "changes".
        using var search = await _client.GetAsync($"/api/v1/admin/audit?targetId={targetId}&pageSize=50");
        using var history = await _client.GetAsync($"/api/v1/admin/audit/{SnapshotTargetType}/{targetId}");
        var historyText = await history.Content.ReadAsStringAsync();
        history.StatusCode.Should().Be(HttpStatusCode.OK, because: $"the legacy read must succeed ({historyText})");
        foreach (var source in new[] { await AuditBodies.ItemsAsync(search), AuditBodies.ArrayOf(historyText) })
        {
            source.Should().HaveCount(2);
            ShouldServeBothSnapshots(
                LegacyAfter(source.Single(r => AuditBodies.StringOf(r, "entryId") == earlier)),
                LegacyAfter(source.Single(r => AuditBodies.StringOf(r, "entryId") == later)));
        }
    }

    private const string SnapshotTargetType = "snapshot";

    private static JsonElement LegacyAfter(JsonElement entry) =>
        AuditBodies.Member(AuditBodies.Member(entry, "changes"), "after");

    private static void ShouldServeBothSnapshots(JsonElement earlierAfter, JsonElement laterAfter)
    {
        earlierAfter.ValueKind.Should().Be(JsonValueKind.String, because: "an earlier text snapshot is served as stored");
        earlierAfter.GetString().Should().Be(EarlierText);
        laterAfter.ValueKind.Should().Be(JsonValueKind.Object);
        AuditBodies.StringOf(laterAfter, "type").Should().Be("Customer");
    }

    [Fact]
    public async Task Export_ShouldCountTheEarlierTextSnapshot_WhenFormatCsv()
    {
        var prefix = NewPrefix();
        var earlier = await SeedAsync(prefix + "earlier", changes: new AuditChanges(null, StringElement(EarlierText)));
        using var structured = JsonDocument.Parse("""{"name":"TENANT-A"}""");
        var later = await SeedAsync(prefix + "later", changes: new AuditChanges(null, structured.RootElement.Clone()));

        using var response = await _client.GetAsync($"/api/v1/admin/audit/export?format=csv&actionPrefix={prefix}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        AuditBodies.CsvEntryIds(await response.Content.ReadAsStringAsync()).Should().BeEquivalentTo([earlier, later]);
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

    private async Task<string> SeedAsync(string action, AuditChanges? changes, string? targetId = null)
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
            TargetId = targetId,
            TargetType = targetId is null ? null : SnapshotTargetType,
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

    private static JsonElement StringElement(string text) =>
        JsonSerializer.SerializeToElement(text, ApiJsonContext.Default.String);
}
