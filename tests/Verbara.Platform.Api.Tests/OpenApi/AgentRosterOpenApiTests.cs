using System.Net;
using System.Text.Json.Nodes;

namespace Verbara.Platform.Api.Tests.OpenApi;

/// <summary>
/// supervisors-read-the-agent-roster (task 3.3): the emitted document has <c>GET /api/v1/roster/agents</c> with its 200
/// paged envelope of <c>AgentRosterItemDto</c>, the permission's 403 and the operational gate's 409, and the item's
/// schema names the seven members. Platform.Web generates its types from this document.
/// </summary>
public sealed class AgentRosterOpenApiTests : IClassFixture<SupervisorListenOpenApiTests.OpenApiFactory>
{
    private const string RosterPath = "/api/v{version}/roster/agents";

    private readonly SupervisorListenOpenApiTests.OpenApiFactory _factory;

    public AgentRosterOpenApiTests(SupervisorListenOpenApiTests.OpenApiFactory factory) => _factory = factory;

    [Fact]
    public async Task ListRosterAgents_ShouldDeclare200WithThePagedRoster_WhenTheDocumentIsEmitted()
    {
        var (responses, _) = await ReadAsync();

        responses.ContainsKey("200").Should().BeTrue();
        SchemaName(responses["200"]!["content"]?["application/json"]?["schema"])
            .Should().Be("PagedResultOfAgentRosterItemDto");
    }

    [Theory]
    [InlineData("403")]
    [InlineData("409")]
    public async Task ListRosterAgents_ShouldDeclareTheRefusal_WhenTheDocumentIsEmitted(string status)
    {
        var (responses, _) = await ReadAsync();

        responses.ContainsKey(status).Should().BeTrue(
            $"the roster answers {status}; the operation declares {string.Join(", ", responses.Select(kv => kv.Key))}");
    }

    [Fact]
    public async Task ListRosterAgents_ShouldDeclareTheGatesProblemOnThe409_WhenTheDocumentIsEmitted()
    {
        var (responses, _) = await ReadAsync();

        SchemaName(responses["409"]!["content"]?["application/json"]?["schema"])
            .Should().Be("TenantTypeMismatchProblem");
    }

    [Fact]
    public async Task AgentRosterItemDto_ShouldNameTheSevenMembers_WhenTheDocumentIsEmitted()
    {
        var (_, schemas) = await ReadAsync();

        schemas.ContainsKey("AgentRosterItemDto").Should().BeTrue();
        schemas["AgentRosterItemDto"]!["properties"]!.AsObject().Select(kv => kv.Key).Should().BeEquivalentTo(
            "id", "displayName", "state", "stateChangedAt", "teamId", "teamName", "canAcceptWork");
    }

    private async Task<(JsonObject Responses, JsonObject Schemas)> ReadAsync()
    {
        using var client = _factory.CreateClient();
        using var response = await client.GetAsync("/openapi/v1.json");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var document = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        var paths = document["paths"]!.AsObject();

        paths.ContainsKey(RosterPath).Should().BeTrue(
            $"the document names {RosterPath}; its roster paths are {string.Join(", ", paths.Select(kv => kv.Key).Where(k => k.Contains("roster", StringComparison.Ordinal)))}");
        var operation = paths[RosterPath]!["get"];
        operation.Should().NotBeNull($"{RosterPath} has a get operation");
        return (operation!["responses"]!.AsObject(), document["components"]!["schemas"]!.AsObject());
    }

    /// <summary>The component name a schema refers to, or <see langword="null"/> when it is no reference.</summary>
    private static string? SchemaName(JsonNode? schema)
    {
        var reference = schema?["$ref"]?.GetValue<string>();
        return reference?["#/components/schemas/".Length..];
    }
}
