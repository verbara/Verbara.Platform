using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Verbara.Platform.Api.Endpoints;
using Verbara.Platform.Api.Serialization;
using Verbara.Platform.Core;
using Verbara.Platform.Queues;

namespace Verbara.Platform.Api.Tests.Roster;

/// <summary>
/// supervisors-read-the-agent-roster (design D2, spec "Each roster item SHALL carry exactly the monitoring fields" and
/// "Null values are written, not omitted"). The options are the ones the running host serves HTTP bodies with, read
/// from its container (<c>ConfigureHttpJsonOptions</c> in <c>Program.cs</c>), not a copy of them: both of the host's
/// serializers omit nulls (<c>WhenWritingNull</c>), and the item must still write all seven members. The test host
/// keeps the reflection fallback that the AOT host does not have, so registration in <see cref="ApiJsonContext"/> is
/// checked on the context itself.
/// </summary>
public sealed class AgentRosterItemSerializationTests : IClassFixture<AuthenticatedPlatformApiFactory>
{
    private static readonly string[] Members =
        ["id", "displayName", "state", "stateChangedAt", "teamId", "teamName", "canAcceptWork"];

    private readonly JsonSerializerOptions _hostOptions;

    public AgentRosterItemSerializationTests(AuthenticatedPlatformApiFactory factory) =>
        _hostOptions = factory.Services
            .GetRequiredService<IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>().Value.SerializerOptions;

    private JsonObject Write<T>(T value) =>
        JsonNode.Parse(JsonSerializer.Serialize(value, _hostOptions.GetTypeInfo(typeof(T))))!.AsObject();

    [Fact]
    public void Serialize_ShouldWriteTheThreeNullMembersAsExplicitNull_WhenStateChangedAtTeamIdAndTeamNameAreNull()
    {
        var item = new AgentRosterItemDto("agent-1", "Ana Ruiz", AgentState.Offline, null, null, null, false);

        var body = Write(item);

        body.Select(p => p.Key).Should().BeEquivalentTo(Members);
        foreach (var name in new[] { "stateChangedAt", "teamId", "teamName" })
        {
            body.ContainsKey(name).Should().BeTrue(name);
            body[name].Should().BeNull(name);
        }
    }

    [Theory]
    [InlineData(typeof(AgentRosterItemDto))]
    [InlineData(typeof(PagedResult<AgentRosterItemDto>))]
    public void ApiJsonContext_ShouldCarryTheRosterContract_WhenTheAotHostSerializesIt(Type type)
    {
        // Native AOT has no reflection fallback: a type the source-generated context does not hold cannot be written.
        ApiJsonContext.Default.GetTypeInfo(type).Should().NotBeNull(type.Name);
    }

    [Fact]
    public void Serialize_ShouldWriteTheThreeNullMembersAsExplicitNull_WhenUsingTheContextOptions()
    {
        var item = new AgentRosterItemDto("agent-1", "Ana Ruiz", AgentState.Offline, null, null, null, false);
        var typeInfo = ApiJsonContext.Default.GetTypeInfo(typeof(AgentRosterItemDto));
        typeInfo.Should().NotBeNull();

        var body = JsonNode.Parse(JsonSerializer.Serialize(item, typeInfo!))!.AsObject();

        body.Select(p => p.Key).Should().BeEquivalentTo(Members);
    }

    [Fact]
    public void Serialize_ShouldWriteTheSevenMembersWithAPascalCaseState_WhenEveryMemberIsSet()
    {
        var since = new DateTimeOffset(2026, 12, 10, 10, 15, 0, TimeSpan.Zero);
        var item = new AgentRosterItemDto("agent-1", "Ana Ruiz", AgentState.ACW, since, "t-1", "Billing", false);

        var body = Write(item);

        body.Select(p => p.Key).Should().BeEquivalentTo(Members);
        body["id"]!.GetValue<string>().Should().Be("agent-1");
        body["displayName"]!.GetValue<string>().Should().Be("Ana Ruiz");
        body["state"]!.GetValue<string>().Should().Be("ACW");
        body["stateChangedAt"]!.GetValue<DateTimeOffset>().Should().Be(since);
        body["teamId"]!.GetValue<string>().Should().Be("t-1");
        body["teamName"]!.GetValue<string>().Should().Be("Billing");
        body["canAcceptWork"]!.GetValue<bool>().Should().BeFalse();
    }

    [Fact]
    public void Serialize_ShouldWriteTheNullMembersInsideThePagedEnvelope_WhenARosterPageIsWritten()
    {
        var page = new PagedResult<AgentRosterItemDto>(
            [new AgentRosterItemDto("agent-1", "Ana Ruiz", AgentState.Available, null, null, null, true)], 1, 1, 100);

        var body = Write(page);

        body["totalCount"]!.GetValue<int>().Should().Be(1);
        var item = body["items"]!.AsArray().Should().ContainSingle().Subject!.AsObject();
        item.Select(p => p.Key).Should().BeEquivalentTo(Members);
        item["state"]!.GetValue<string>().Should().Be("Available");
    }
}
