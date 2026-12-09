using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Verbara.Platform.Api.Dtos;
using Verbara.Platform.Api.Endpoints;
using Verbara.Platform.Api.Serialization;
using Verbara.Platform.Queues;

namespace Verbara.Platform.Api.Tests.Csat;

/// <summary>
/// csat-reaches-the-customer task 1.3 (design D-settings-api, audit round 2 F4): the queue CSAT wire shape frozen by
/// <c>Csat/Fixtures/queue-csat-config.v2.json</c> (queue-csat-drops-template-choice: three members, no
/// <c>promptTemplateId</c>). Both host serializers omit nulls (<c>WhenWritingNull</c>), and the fixture freezes
/// <c>"csat": null</c> on a queue without CSAT and an explicit null for <c>preferredChannel</c>, so that member is
/// written even when null. A body that still carries <c>promptTemplateId</c> reads as if it were absent. The first options are the host's HTTP JSON
/// options (<c>Program.cs</c>, <c>ConfigureHttpJsonOptions</c>); the context's own are checked too.
/// </summary>
public sealed class QueueCsatConfigSerializationTests
{
    private static readonly JsonObject Fixture = JsonNode.Parse(
        File.ReadAllText(Path.Join(AppContext.BaseDirectory, "Csat", "Fixtures", "queue-csat-config.v2.json")))!.AsObject();

    private static JsonSerializerOptions HostOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };
        options.TypeInfoResolverChain.Insert(0, ApiJsonContext.Default);
        return options;
    }

    private static QueueDto QueueWithoutCsat() => new(
        "queue-1", "Support", true, null, null, null, new WrapUpConfig(), [], false,
        new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero));

    public static TheoryData<string> Serializers => new() { "host", "context" };

    private static JsonObject Serialize<T>(T value, string serializer) => JsonNode.Parse(serializer == "host"
        ? JsonSerializer.Serialize(value, HostOptions().GetTypeInfo(typeof(T)))
        : JsonSerializer.Serialize(value, typeof(T), ApiJsonContext.Default))!.AsObject();

    [Theory]
    [MemberData(nameof(Serializers))]
    public void Serialize_ShouldWriteCsatAsExplicitNull_WhenTheQueueHasNoCsatConfig(string serializer)
    {
        var body = Serialize(QueueWithoutCsat(), serializer);

        var expected = Fixture["_examples"]!["queueDtoWithoutCsat"]!.AsObject();
        body.ContainsKey("csat").Should().BeTrue("the fixture freezes \"csat\": null on a queue without CSAT");
        JsonNode.DeepEquals(body["csat"], expected["csat"]).Should().BeTrue();
    }

    [Theory]
    [MemberData(nameof(Serializers))]
    public void Serialize_ShouldWritePreferredChannelAsExplicitNullAndNoTemplate_WhenPreferredChannelIsNull(string serializer)
    {
        var body = Serialize(new QueueCsatConfigDto(true, null, 30), serializer);

        var frozen = Fixture["csat"]!.AsObject();
        body.Select(p => p.Key).Should().Equal(frozen.Select(p => p.Key), "the wire object has exactly the fixture's members");
        body.ContainsKey("preferredChannel").Should().BeTrue();
        body["preferredChannel"].Should().BeNull();
        body.ContainsKey("promptTemplateId").Should().BeFalse("queue-csat-drops-template-choice removed the member");
    }

    [Theory]
    [MemberData(nameof(Serializers))]
    public void Deserialize_ShouldIgnoreThePromptTemplateId_WhenAnOlderClientStillSendsIt(string serializer)
    {
        const string Body = """{"enabled":true,"preferredChannel":"sms","promptTemplateId":"tpl-old","samplingRatePercent":40}""";

        var dto = serializer == "host"
            ? JsonSerializer.Deserialize(Body, (System.Text.Json.Serialization.Metadata.JsonTypeInfo<QueueCsatConfigDto>)HostOptions().GetTypeInfo(typeof(QueueCsatConfigDto)))
            : JsonSerializer.Deserialize(Body, ApiJsonContext.Default.QueueCsatConfigDto);

        dto.Should().Be(new QueueCsatConfigDto(true, "sms", 40));
    }

    [Theory]
    [MemberData(nameof(Serializers))]
    public void Serialize_ShouldEqualTheFixture_WhenTheConfigIsTheFrozenExample(string serializer)
    {
        var body = Serialize(new QueueCsatConfigDto(true, "email", 30), serializer);

        JsonNode.DeepEquals(body, Fixture["csat"]).Should().BeTrue(body.ToJsonString());
    }
}
