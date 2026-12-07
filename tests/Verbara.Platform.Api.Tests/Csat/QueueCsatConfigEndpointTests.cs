using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions.Execution;
using Microsoft.Extensions.DependencyInjection;
using Verbara.Platform.Core;
using Verbara.Platform.Queues;
using Verbara.Platform.Surveys;
using Verbara.Sdk.Pro.CsatRunner.Contracts;

namespace Verbara.Platform.Api.Tests.Csat;

/// <summary>
/// csat-reaches-the-customer task 1.3 (design D-settings-api; spec csat "Per-queue CSAT configuration"): an
/// <c>AdminOnly</c> caller writes a queue's CSAT settings through the optional <c>csat</c> member of the queue create
/// and update bodies and reads them as <c>QueueDto.csat</c>. Absent keeps, present replaces whole, <c>null</c> keeps;
/// a rate outside 0..100, a channel outside the set and a template of another tenant are refused with 400 and change
/// nothing. The stored template id is not read at dispatch.
/// </summary>
public sealed class QueueCsatConfigEndpointTests : IClassFixture<AuthenticatedPlatformApiFactory>
{
    private const string OtherTenant = "globex-csat-13";

    private readonly AuthenticatedPlatformApiFactory _factory;
    private readonly HttpClient _client;

    public QueueCsatConfigEndpointTests(AuthenticatedPlatformApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreateAuthenticatedClient();
    }

    private static Dictionary<string, object?> Csat(bool enabled, string? channel, string? templateId, int rate) =>
        new Dictionary<string, object?>
        {
            ["enabled"] = enabled,
            ["preferredChannel"] = channel,
            ["promptTemplateId"] = templateId,
            ["samplingRatePercent"] = rate,
        };

    private async Task<JsonObject> CreateQueueAsync(Dictionary<string, object?>? csat = null)
    {
        var body = new Dictionary<string, object?> { ["name"] = $"csat-{Guid.NewGuid():N}" };
        if (csat is not null)
            body["csat"] = csat;
        using var response = await _client.PostAsync("/api/admin/queues", JsonContent.Create(body));
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Created, text);
        return JsonNode.Parse(text)!.AsObject();
    }

    private async Task<(HttpStatusCode Status, string Body)> UpdateAsync(string queueId, Dictionary<string, object?> body)
    {
        using var response = await _client.PutAsync($"/api/admin/queues/{queueId}", JsonContent.Create(body));
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private async Task<JsonObject> ReadAsync(string queueId)
    {
        using var response = await _client.GetAsync($"/api/admin/queues/{queueId}");
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, text);
        return JsonNode.Parse(text)!.AsObject();
    }

    private static string IdOf(JsonObject queue) => queue["id"]!.GetValue<string>();

    private static JsonNode? CsatOf(JsonObject queue) => queue["csat"];

    private static JsonNode Expected(bool enabled, string? channel, string? templateId, int rate) =>
        JsonNode.Parse(
            $$"""
            {"enabled":{{(enabled ? "true" : "false")}},"preferredChannel":{{(channel is null ? "null" : $"\"{channel}\"")}},"promptTemplateId":{{(templateId is null ? "null" : $"\"{templateId}\"")}},"samplingRatePercent":{{rate}}}
            """)!;

    private async Task<string> SeedTemplateAsync(string tenant, string channel = "email", bool isDefault = false, string subject = "Subject")
    {
        var entry = new CsatTemplateEntry
        {
            TemplateId = EntityId.New(),
            TenantId = new TenantId(tenant),
            Channel = channel,
            Locale = "en-US",
            Subject = subject,
            Body = $"{subject} body",
            IsDefault = isDefault,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        await _factory.Services.GetRequiredService<ICsatTemplateStore>().SaveAsync(entry, CancellationToken.None);
        return entry.TemplateId.Value;
    }

    [Fact]
    public async Task GetQueue_ShouldReadCsatNull_WhenTheQueueHasNoStoredConfig()
    {
        var created = await CreateQueueAsync();

        var read = await ReadAsync(IdOf(created));

        using var scope = new AssertionScope();
        created.ContainsKey("csat").Should().BeTrue();
        CsatOf(created).Should().BeNull();
        read.ContainsKey("csat").Should().BeTrue("a queue with no stored config reads \"csat\": null");
        CsatOf(read).Should().BeNull();
    }

    [Fact]
    public async Task UpdateQueue_ShouldRoundTripTheCsatConfig_WhenAnAdminSetsIt()
    {
        var queueId = IdOf(await CreateQueueAsync());

        var (status, body) = await UpdateAsync(queueId, new() { ["csat"] = Csat(true, "webchat", null, 20) });
        var read = await ReadAsync(queueId);

        using var scope = new AssertionScope();
        status.Should().Be(HttpStatusCode.OK, body);
        JsonNode.DeepEquals(CsatOf(read), Expected(true, "webchat", null, 20)).Should().BeTrue(read.ToJsonString());
    }

    [Fact]
    public async Task CreateQueue_ShouldStoreTheCsatConfig_WhenTheBodyCarriesIt()
    {
        var created = await CreateQueueAsync(Csat(true, null, null, 100));

        var read = await ReadAsync(IdOf(created));

        using var scope = new AssertionScope();
        JsonNode.DeepEquals(CsatOf(created), Expected(true, null, null, 100)).Should().BeTrue(created.ToJsonString());
        JsonNode.DeepEquals(CsatOf(read), Expected(true, null, null, 100)).Should().BeTrue(read.ToJsonString());
    }

    [Theory]
    [InlineData(101)]
    [InlineData(-1)]
    public async Task UpdateQueue_ShouldAnswer400AndKeepTheConfig_WhenTheSamplingRateIsOutside0To100(int rate)
    {
        var queueId = IdOf(await CreateQueueAsync(Csat(true, "email", null, 50)));

        var (status, body) = await UpdateAsync(queueId, new() { ["csat"] = Csat(true, "email", null, rate) });
        var read = await ReadAsync(queueId);

        using var scope = new AssertionScope();
        status.Should().Be(HttpStatusCode.BadRequest, body);
        JsonNode.DeepEquals(CsatOf(read), Expected(true, "email", null, 50)).Should().BeTrue(read.ToJsonString());
    }

    [Fact]
    public async Task CreateQueue_ShouldAnswer400_WhenTheSamplingRateIs101()
    {
        var body = new Dictionary<string, object?> { ["name"] = $"csat-{Guid.NewGuid():N}", ["csat"] = Csat(true, "email", null, 101) };

        using var response = await _client.PostAsync("/api/admin/queues", JsonContent.Create(body));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task UpdateQueue_ShouldAnswer400AndKeepTheConfig_WhenThePreferredChannelIsOutsideTheSet()
    {
        var queueId = IdOf(await CreateQueueAsync(Csat(true, "email", null, 50)));

        var (status, body) = await UpdateAsync(queueId, new() { ["csat"] = Csat(true, "fax", null, 30) });
        var read = await ReadAsync(queueId);

        using var scope = new AssertionScope();
        status.Should().Be(HttpStatusCode.BadRequest, body);
        JsonNode.DeepEquals(CsatOf(read), Expected(true, "email", null, 50)).Should().BeTrue(read.ToJsonString());
    }

    [Theory]
    [InlineData("voice")]
    [InlineData("webchat")]
    [InlineData("email")]
    [InlineData("sms")]
    public async Task UpdateQueue_ShouldAcceptThePreferredChannel_WhenItIsInTheSet(string channel)
    {
        var queueId = IdOf(await CreateQueueAsync());

        var (status, body) = await UpdateAsync(queueId, new() { ["csat"] = Csat(true, channel, null, 30) });

        status.Should().Be(HttpStatusCode.OK, body);
        CsatOf(await ReadAsync(queueId))!["preferredChannel"]!.GetValue<string>().Should().Be(channel);
    }

    [Fact]
    public async Task UpdateQueue_ShouldReplaceTheStoredConfigWhole_WhenTheBodyCarriesCsat()
    {
        var queueId = IdOf(await CreateQueueAsync(Csat(true, "email", null, 50)));

        var (status, body) = await UpdateAsync(queueId, new() { ["csat"] = Csat(false, null, null, 50) });
        var read = await ReadAsync(queueId);

        using var scope = new AssertionScope();
        status.Should().Be(HttpStatusCode.OK, body);
        JsonNode.DeepEquals(CsatOf(read), Expected(false, null, null, 50)).Should().BeTrue(read.ToJsonString());
    }

    [Fact]
    public async Task UpdateQueue_ShouldKeepTheStoredConfig_WhenTheBodySendsCsatNull()
    {
        var queueId = IdOf(await CreateQueueAsync(Csat(true, "sms", null, 40)));

        var (status, body) = await UpdateAsync(queueId, new() { ["csat"] = null });
        var read = await ReadAsync(queueId);

        using var scope = new AssertionScope();
        status.Should().Be(HttpStatusCode.OK, body);
        JsonNode.DeepEquals(CsatOf(read), Expected(true, "sms", null, 40)).Should().BeTrue("null means unchanged");
    }

    [Fact]
    public async Task UpdateQueue_ShouldKeepTheStoredConfig_WhenOnlyTheNameChanges()
    {
        var queueId = IdOf(await CreateQueueAsync(Csat(true, null, null, 50)));

        var (status, body) = await UpdateAsync(queueId, new() { ["name"] = $"renamed-{Guid.NewGuid():N}" });
        var read = await ReadAsync(queueId);

        using var scope = new AssertionScope();
        status.Should().Be(HttpStatusCode.OK, body);
        CsatOf(read)!["enabled"]!.GetValue<bool>().Should().BeTrue();
        CsatOf(read)!["samplingRatePercent"]!.GetValue<int>().Should().Be(50);
    }

    [Fact]
    public async Task UpdateQueue_ShouldAnswer400AndKeepTheConfig_WhenTheTemplateBelongsToAnotherTenant()
    {
        var foreignTemplate = await SeedTemplateAsync(OtherTenant);
        var queueId = IdOf(await CreateQueueAsync(Csat(true, "email", null, 50)));

        var (status, body) = await UpdateAsync(queueId, new() { ["csat"] = Csat(true, "email", foreignTemplate, 50) });
        var read = await ReadAsync(queueId);

        using var scope = new AssertionScope();
        status.Should().Be(HttpStatusCode.BadRequest, body);
        JsonNode.DeepEquals(CsatOf(read), Expected(true, "email", null, 50)).Should().BeTrue(read.ToJsonString());
    }

    [Fact]
    public async Task UpdateQueue_ShouldStoreTheTemplateId_WhenTheTemplateBelongsToTheCallersTenant()
    {
        var ownTemplate = await SeedTemplateAsync(AuthenticatedPlatformApiFactory.TestTenantId);
        var queueId = IdOf(await CreateQueueAsync());

        var (status, body) = await UpdateAsync(queueId, new() { ["csat"] = Csat(true, "email", ownTemplate, 50) });

        status.Should().Be(HttpStatusCode.OK, body);
        CsatOf(await ReadAsync(queueId))!["promptTemplateId"]!.GetValue<string>().Should().Be(ownTemplate);
    }

    [Fact]
    public async Task GetTemplateAsync_ShouldReturnTheChainsTemplate_WhenTheQueueStoresAnotherTemplateId()
    {
        var tenant = $"tenant-csat-13-{Guid.NewGuid():N}";
        await SeedTemplateAsync(tenant, isDefault: true, subject: "Chain default");
        var stored = await SeedTemplateAsync(tenant, isDefault: false, subject: "Stored on the queue");
        await _factory.Services.GetRequiredService<IQueueStore>().SaveAsync(new Queue
        {
            QueueId = EntityId.New(),
            TenantId = new TenantId(tenant),
            Name = "Billing",
            Csat = new CsatConfig(true, "email", EntityId.From(stored), 100),
            CreatedAt = DateTimeOffset.UtcNow,
        }, CancellationToken.None);
        var provider = _factory.Services.GetRequiredService<ICsatTemplateProvider>();

        var resolved = await provider.GetTemplateAsync(tenant, "email", "en-US", CancellationToken.None);

        using var scope = new AssertionScope();
        resolved!.Subject.Should().Be("Chain default", "the provider resolves by tenant, channel and locale only");
        resolved.Body.Should().Be("Chain default body");
    }
}
