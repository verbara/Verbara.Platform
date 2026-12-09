using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions.Execution;
using Microsoft.Extensions.DependencyInjection;
using Verbara.Platform.Core;
using Verbara.Platform.Surveys;

namespace Verbara.Platform.Api.Tests.Csat;

/// <summary>
/// csat-reaches-the-customer task 1.3 (design D-settings-api; spec csat "Per-queue CSAT configuration"): an
/// <c>AdminOnly</c> caller writes a queue's CSAT settings through the optional <c>csat</c> member of the queue create
/// and update bodies and reads them as <c>QueueDto.csat</c>. Absent keeps, present replaces whole, <c>null</c> keeps;
/// a rate outside 0..100 and a channel outside the set are refused with 400 and change nothing. queue-csat-drops-template-choice
/// (owner ruling 2026-12-09): the config has no template member; one an older client still sends is ignored.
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

    private static Dictionary<string, object?> Csat(bool enabled, string? channel, int rate) =>
        new Dictionary<string, object?>
        {
            ["enabled"] = enabled,
            ["preferredChannel"] = channel,
            ["samplingRatePercent"] = rate,
        };

    /// <summary>The body an older client still sends: the three members plus the removed <c>promptTemplateId</c>.</summary>
    private static Dictionary<string, object?> CsatWithTemplate(bool enabled, string? channel, string templateId, int rate)
    {
        var csat = Csat(enabled, channel, rate);
        csat["promptTemplateId"] = templateId;
        return csat;
    }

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

    private static JsonNode Expected(bool enabled, string? channel, int rate) =>
        JsonNode.Parse(
            $$"""
            {"enabled":{{(enabled ? "true" : "false")}},"preferredChannel":{{(channel is null ? "null" : $"\"{channel}\"")}},"samplingRatePercent":{{rate}}}
            """)!;

    private async Task<string> SeedTemplateAsync(string tenant)
    {
        var entry = new CsatTemplateEntry
        {
            TemplateId = EntityId.New(),
            TenantId = new TenantId(tenant),
            Channel = "email",
            Locale = "en-US",
            Subject = "Subject",
            Body = "Subject body",
            IsDefault = false,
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

        var (status, body) = await UpdateAsync(queueId, new() { ["csat"] = Csat(true, "webchat", 20) });
        var read = await ReadAsync(queueId);

        using var scope = new AssertionScope();
        status.Should().Be(HttpStatusCode.OK, body);
        JsonNode.DeepEquals(CsatOf(read), Expected(true, "webchat", 20)).Should().BeTrue(read.ToJsonString());
    }

    [Fact]
    public async Task CreateQueue_ShouldStoreTheCsatConfig_WhenTheBodyCarriesIt()
    {
        var created = await CreateQueueAsync(Csat(true, null, 100));

        var read = await ReadAsync(IdOf(created));

        using var scope = new AssertionScope();
        JsonNode.DeepEquals(CsatOf(created), Expected(true, null, 100)).Should().BeTrue(created.ToJsonString());
        JsonNode.DeepEquals(CsatOf(read), Expected(true, null, 100)).Should().BeTrue(read.ToJsonString());
    }

    [Theory]
    [InlineData(101)]
    [InlineData(-1)]
    public async Task UpdateQueue_ShouldAnswer400AndKeepTheConfig_WhenTheSamplingRateIsOutside0To100(int rate)
    {
        var queueId = IdOf(await CreateQueueAsync(Csat(true, "email", 50)));

        var (status, body) = await UpdateAsync(queueId, new() { ["csat"] = Csat(true, "email", rate) });
        var read = await ReadAsync(queueId);

        using var scope = new AssertionScope();
        status.Should().Be(HttpStatusCode.BadRequest, body);
        JsonNode.DeepEquals(CsatOf(read), Expected(true, "email", 50)).Should().BeTrue(read.ToJsonString());
    }

    [Fact]
    public async Task CreateQueue_ShouldAnswer400_WhenTheSamplingRateIs101()
    {
        var body = new Dictionary<string, object?> { ["name"] = $"csat-{Guid.NewGuid():N}", ["csat"] = Csat(true, "email", 101) };

        using var response = await _client.PostAsync("/api/admin/queues", JsonContent.Create(body));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task UpdateQueue_ShouldAnswer400AndKeepTheConfig_WhenThePreferredChannelIsOutsideTheSet()
    {
        var queueId = IdOf(await CreateQueueAsync(Csat(true, "email", 50)));

        var (status, body) = await UpdateAsync(queueId, new() { ["csat"] = Csat(true, "fax", 30) });
        var read = await ReadAsync(queueId);

        using var scope = new AssertionScope();
        status.Should().Be(HttpStatusCode.BadRequest, body);
        JsonNode.DeepEquals(CsatOf(read), Expected(true, "email", 50)).Should().BeTrue(read.ToJsonString());
    }

    [Theory]
    [InlineData("voice")]
    [InlineData("webchat")]
    [InlineData("email")]
    [InlineData("sms")]
    public async Task UpdateQueue_ShouldAcceptThePreferredChannel_WhenItIsInTheSet(string channel)
    {
        var queueId = IdOf(await CreateQueueAsync());

        var (status, body) = await UpdateAsync(queueId, new() { ["csat"] = Csat(true, channel, 30) });

        status.Should().Be(HttpStatusCode.OK, body);
        CsatOf(await ReadAsync(queueId))!["preferredChannel"]!.GetValue<string>().Should().Be(channel);
    }

    [Fact]
    public async Task UpdateQueue_ShouldReplaceTheStoredConfigWhole_WhenTheBodyCarriesCsat()
    {
        var queueId = IdOf(await CreateQueueAsync(Csat(true, "email", 50)));

        var (status, body) = await UpdateAsync(queueId, new() { ["csat"] = Csat(false, null, 50) });
        var read = await ReadAsync(queueId);

        using var scope = new AssertionScope();
        status.Should().Be(HttpStatusCode.OK, body);
        JsonNode.DeepEquals(CsatOf(read), Expected(false, null, 50)).Should().BeTrue(read.ToJsonString());
    }

    [Fact]
    public async Task UpdateQueue_ShouldKeepTheStoredConfig_WhenTheBodySendsCsatNull()
    {
        var queueId = IdOf(await CreateQueueAsync(Csat(true, "sms", 40)));

        var (status, body) = await UpdateAsync(queueId, new() { ["csat"] = null });
        var read = await ReadAsync(queueId);

        using var scope = new AssertionScope();
        status.Should().Be(HttpStatusCode.OK, body);
        JsonNode.DeepEquals(CsatOf(read), Expected(true, "sms", 40)).Should().BeTrue("null means unchanged");
    }

    [Fact]
    public async Task UpdateQueue_ShouldKeepTheStoredConfig_WhenOnlyTheNameChanges()
    {
        var queueId = IdOf(await CreateQueueAsync(Csat(true, null, 50)));

        var (status, body) = await UpdateAsync(queueId, new() { ["name"] = $"renamed-{Guid.NewGuid():N}" });
        var read = await ReadAsync(queueId);

        using var scope = new AssertionScope();
        status.Should().Be(HttpStatusCode.OK, body);
        CsatOf(read)!["enabled"]!.GetValue<bool>().Should().BeTrue();
        CsatOf(read)!["samplingRatePercent"]!.GetValue<int>().Should().Be(50);
    }

    [Fact]
    public async Task UpdateQueue_ShouldIgnoreThePromptTemplateId_WhenAnOlderClientStillSendsIt()
    {
        var foreignTemplate = await SeedTemplateAsync(OtherTenant);
        var queueId = IdOf(await CreateQueueAsync(Csat(true, "email", 50)));

        var (status, body) = await UpdateAsync(queueId, new() { ["csat"] = CsatWithTemplate(true, "sms", foreignTemplate, 40) });
        var read = await ReadAsync(queueId);

        using var scope = new AssertionScope();
        status.Should().Be(HttpStatusCode.OK, body);
        JsonNode.DeepEquals(CsatOf(read), Expected(true, "sms", 40)).Should().BeTrue(read.ToJsonString());
        CsatOf(read)!.AsObject().ContainsKey("promptTemplateId").Should().BeFalse("the member was removed from the wire");
    }

    [Fact]
    public async Task CreateQueue_ShouldIgnoreThePromptTemplateId_WhenTheIdNamesNoTemplate()
    {
        var created = await CreateQueueAsync(CsatWithTemplate(true, null, "no-such-template", 100));

        var read = await ReadAsync(IdOf(created));

        using var scope = new AssertionScope();
        JsonNode.DeepEquals(CsatOf(created), Expected(true, null, 100)).Should().BeTrue(created.ToJsonString());
        JsonNode.DeepEquals(CsatOf(read), Expected(true, null, 100)).Should().BeTrue(read.ToJsonString());
    }
}
