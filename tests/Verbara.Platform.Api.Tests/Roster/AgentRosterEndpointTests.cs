using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Verbara.Platform.Api.Endpoints;
using Verbara.Platform.Api.Tests.Conversations;
using Verbara.Platform.Core;
using Verbara.Platform.Identity;
using Verbara.Platform.Queues;

namespace Verbara.Platform.Api.Tests.Roster;

/// <summary>
/// supervisors-read-the-agent-roster: <c>GET /api/v1/roster/agents</c> over the real pipeline, with the real role
/// templates, the real in-memory stores and the real account statuses (spec <c>agent-roster</c>, design D1-D5).
/// </summary>
public sealed class AgentRosterEndpointTests : IClassFixture<AgentRosterApiFactory>
{
    private const string Route = "/api/v1/roster/agents";

    private static readonly string[] Members =
        ["id", "displayName", "state", "stateChangedAt", "teamId", "teamName", "canAcceptWork"];

    private readonly AgentRosterApiFactory _factory;

    public AgentRosterEndpointTests(AgentRosterApiFactory factory)
    {
        _factory = factory;
        _factory.ClearTargets();
    }

    private HttpClient SupervisorClient() => _factory.ClientFor(_factory.NewUser(UserRole.Supervisor, "monitor"));

    private static async Task<JsonObject> ReadBodyAsync(HttpClient client, string uri = Route)
    {
        var response = await client.GetAsync(uri);
        var raw = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, because: $"the response was {raw}");
        return JsonNode.Parse(raw)!.AsObject();
    }

    private static string[] ItemsOf(JsonObject body, string member) =>
        body["items"]!.AsArray().Select(item => item![member]!.GetValue<string>()).ToArray();

    private static JsonObject ItemOf(JsonObject body, string id) =>
        body["items"]!.AsArray().Single(item => item!["id"]!.GetValue<string>() == id)!.AsObject();

    private static int IntOf(JsonObject body, string member) => body[member]!.GetValue<int>();

    // ─── "The roster route SHALL be gated by the monitor permission" ──────────

    [Fact]
    public async Task ListRosterAgents_ShouldReturn200_WhenTheCallerIsASupervisor()
    {
        using var client = SupervisorClient();

        var response = await client.GetAsync(Route);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ListRosterAgents_ShouldReturn200_WhenAManagersRoleClaimIsAgent()
    {
        // The manager template holds contacts:conversation:monitor; the role claim stays Agent, so a role gate
        // (SupervisorPlus) would refuse it.
        var manager = _factory.NewUser(UserRole.Agent, "manager");
        _factory.GrantTemplate(manager, "manager");
        using var client = _factory.ClientFor(manager);

        var response = await client.GetAsync(Route);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ListRosterAgents_ShouldReturnABare403_WhenTheCallerHoldsTheAgentTemplate()
    {
        // The agent template holds reporting:realtime:view and contacts:conversation:transfer, not monitor.
        using var client = _factory.ClientFor(_factory.NewUser(UserRole.Agent, "agent"));

        var response = await client.GetAsync(Route);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await response.Content.ReadAsStringAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task ListRosterAgents_ShouldReturn403_WhenAnImpersonationWasNotMintedTheMonitorPermission()
    {
        var token = _factory.MintImpersonationToken(
            _factory.NewPlatformAdmin(), ["contacts:conversation:transfer", "reporting:realtime:view"], readOnly: false);
        using var client = _factory.CreateBearerClient(token);

        var response = await client.GetAsync(Route);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task ListRosterAgents_ShouldReturn200_WhenAnImpersonationWasMintedTheMonitorPermission()
    {
        var agent = _factory.SeedAgent("Listed");
        var token = _factory.MintImpersonationToken(
            _factory.NewPlatformAdmin(), ["contacts:conversation:monitor"], readOnly: true);
        using var client = _factory.CreateBearerClient(token);

        var body = await ReadBodyAsync(client);

        ItemsOf(body, "id").Should().Equal(agent.AgentId.Value);
    }

    [Fact]
    public async Task ListRosterAgents_ShouldReturn401_WhenThereIsNoCredential()
    {
        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Tenant-Id", ConversationOwnershipApiFactory.CustomerTenantId);

        var response = await client.GetAsync(Route);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task ListRosterAgents_ShouldReturnTheTenantBoundary403_WhenTheHeaderNamesAnotherCustomerTenant()
    {
        var other = _factory.SeedOtherTenantAgent("Globex Gina");
        using var client = SupervisorClient();
        client.DefaultRequestHeaders.Add("X-Tenant-Id", AgentRosterApiFactory.OtherCustomerTenantId);

        var response = await client.GetAsync(Route);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await response.Content.ReadAsStringAsync()).Should().NotContain(other.AgentId.Value);
    }

    [Fact]
    public async Task AdminAgents_ShouldStayClosedToASupervisor_WhenTheRosterIsOpen()
    {
        using var client = SupervisorClient();

        var response = await client.GetAsync("/api/v1/admin/agents");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    // ─── "The roster SHALL list every agent of the caller's tenant and no other" ───

    [Fact]
    public async Task ListRosterAgents_ShouldListTheCallersOwnAgent_WhenTheSupervisorHoldsAnAgentProfile()
    {
        var (user, own) = _factory.NewAgent("supervisor", UserRole.Supervisor);
        _factory.SeedAgent("Someone else");
        using var client = _factory.ClientFor(user);

        var body = await ReadBodyAsync(client);

        ItemsOf(body, "id").Should().Contain(own.AgentId.Value);
        IntOf(body, "totalCount").Should().Be(2);
    }

    [Theory]
    [InlineData(UserStatus.Suspended)]
    [InlineData(UserStatus.Deactivated)]
    public async Task ListRosterAgents_ShouldListTheAgentThatCannotAcceptWork_WhenItsUserIsNotActive(UserStatus status)
    {
        var agent = _factory.SeedAgent("Not active", AgentState.Available, status);
        using var client = SupervisorClient();

        var item = ItemOf(await ReadBodyAsync(client), agent.AgentId.Value);

        item["canAcceptWork"]!.GetValue<bool>().Should().BeFalse();
    }

    [Fact]
    public async Task ListRosterAgents_ShouldListTheAgent_WhenItIsOffline()
    {
        var agent = _factory.SeedAgent("Off shift", AgentState.Offline);
        using var client = SupervisorClient();

        var item = ItemOf(await ReadBodyAsync(client), agent.AgentId.Value);

        item["state"]!.GetValue<string>().Should().Be("Offline");
        item["canAcceptWork"]!.GetValue<bool>().Should().BeFalse();
    }

    [Fact]
    public async Task ListRosterAgents_ShouldListOnlyTheCallersTenant_WhenAnotherTenantHasAgents()
    {
        var other = _factory.SeedOtherTenantAgent("Ana of Globex");
        var own = _factory.SeedAgent("Ana of Acme");
        using var client = SupervisorClient();

        var response = await client.GetAsync($"{Route}?search=ana");
        var raw = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        var body = JsonNode.Parse(raw)!.AsObject();
        ItemsOf(body, "id").Should().Equal(own.AgentId.Value);
        IntOf(body, "totalCount").Should().Be(1);
        raw.Should().NotContain(other.AgentId.Value);
    }

    // ─── "Each roster item SHALL carry exactly the monitoring fields" ─────────

    [Fact]
    public async Task ListRosterAgents_ShouldHoldExactlyTheSevenMembers_WhenTheAgentCarriesAdminData()
    {
        var agent = _factory.SeedAgent("Target");
        agent.Extension = "extension-marker";
        agent.SipPassword = "sip-password-marker";
        agent.PendingState = AgentState.Break;
        agent.PendingReason = "pending-reason-marker";
        agent.Skills = ["skill-marker"];
        agent.CapacityOverride = new ChannelCapacityOverride { MaxVoice = 3 };
        _factory.Save(agent);
        using var client = SupervisorClient();

        var response = await client.GetAsync(Route);
        var raw = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        var body = JsonNode.Parse(raw)!.AsObject();
        body.Select(member => member.Key).Should().Equal(
            "items", "totalCount", "page", "pageSize", "totalPages", "hasNextPage", "hasPreviousPage");
        ItemOf(body, agent.AgentId.Value).Select(member => member.Key).Should().BeEquivalentTo(Members);
        raw.Should().NotContain(agent.UserId.Value)
            .And.NotContain(agent.Extension)
            .And.NotContain("sip-password-marker")
            .And.NotContain("pending-reason-marker")
            .And.NotContain("skill-marker");
    }

    [Fact]
    public async Task ListRosterAgents_ShouldWriteTeamIdAndTeamNameAsExplicitNull_WhenTheAgentHasNoTeam()
    {
        var agent = _factory.SeedAgent("No team");
        using var client = SupervisorClient();

        var item = ItemOf(await ReadBodyAsync(client), agent.AgentId.Value);

        item.Select(member => member.Key).Should().BeEquivalentTo(Members);
        item["teamId"].Should().BeNull();
        item["teamName"].Should().BeNull();
    }

    [Fact]
    public async Task ListRosterAgents_ShouldNameTheTeam_WhenTheAgentsTeamIsInTheTenant()
    {
        var team = _factory.SeedTeam("Billing");
        var agent = _factory.SeedAgent("Teamed");
        agent.TeamId = team.TeamId;
        _factory.Save(agent);
        using var client = SupervisorClient();

        var item = ItemOf(await ReadBodyAsync(client), agent.AgentId.Value);

        item["teamId"]!.GetValue<string>().Should().Be(team.TeamId.Value);
        item["teamName"]!.GetValue<string>().Should().Be("Billing");
    }

    [Fact]
    public async Task ListRosterAgents_ShouldWriteANullTeamName_WhenTheTeamIdNamesNoTeamOfTheTenant()
    {
        var dangling = _factory.SeedAgent("Dangling");
        dangling.TeamId = EntityId.From($"team-missing-{Guid.NewGuid():N}");
        _factory.Save(dangling);
        // A team of another tenant is no team of this one: its name never crosses over.
        _factory.EnsureOtherTenant();
        var foreign = _factory.SeedTeam("Globex team", AgentRosterApiFactory.OtherTenant);
        var crossed = _factory.SeedAgent("Crossed");
        crossed.TeamId = foreign.TeamId;
        _factory.Save(crossed);
        using var client = SupervisorClient();

        var body = await ReadBodyAsync(client);

        var danglingItem = ItemOf(body, dangling.AgentId.Value);
        danglingItem["teamId"]!.GetValue<string>().Should().Be(dangling.TeamId.Value.Value);
        danglingItem.ContainsKey("teamName").Should().BeTrue();
        danglingItem["teamName"].Should().BeNull();
        var crossedItem = ItemOf(body, crossed.AgentId.Value);
        crossedItem["teamId"]!.GetValue<string>().Should().Be(foreign.TeamId.Value);
        crossedItem["teamName"].Should().BeNull();
    }

    [Fact]
    public async Task ListRosterAgents_ShouldNameEveryTeam_WhenTheTenantHasMoreTeamsThanOnePage()
    {
        // One team more than a page of the team walk, with an agent on each: whichever team the store returns on the
        // second page, its agent is named only when the walk reads past the first page.
        var count = AgentRosterEndpoints.TeamPageSize + 1;
        var expected = new Dictionary<string, string>();
        for (var i = 0; i < count; i++)
        {
            var team = _factory.SeedTeam($"Team {i:D3}");
            var agent = _factory.SeedAgent($"Agent {i:D3}");
            agent.TeamId = team.TeamId;
            _factory.Save(agent);
            expected[agent.AgentId.Value] = team.Name;
        }
        using var client = SupervisorClient();

        var first = await ReadBodyAsync(client, $"{Route}?page=1&pageSize=200");
        var second = await ReadBodyAsync(client, $"{Route}?page=2&pageSize=200");

        var named = first["items"]!.AsArray().Concat(second["items"]!.AsArray())
            .ToDictionary(item => item!["id"]!.GetValue<string>(), item => item!["teamName"]?.GetValue<string>());
        named.Should().BeEquivalentTo(expected);
    }

    [Fact]
    public async Task ListRosterAgents_ShouldWriteTheCreationTime_WhenTheAgentsStateHasNotChanged()
    {
        var agent = _factory.SeedAgent("New agent");
        using var client = SupervisorClient();

        var item = ItemOf(await ReadBodyAsync(client), agent.AgentId.Value);

        item["stateChangedAt"]!.GetValue<DateTimeOffset>().Should().Be(agent.CreatedAt);
    }

    // ─── "canAcceptWork SHALL follow the routing rule" ────────────────────────

    [Theory]
    [InlineData(AgentState.Available, UserStatus.Active, true)]
    [InlineData(AgentState.Busy, UserStatus.Active, true)]
    [InlineData(AgentState.Available, UserStatus.Suspended, false)]
    [InlineData(AgentState.ACW, UserStatus.Active, false)]
    [InlineData(AgentState.Break, UserStatus.Active, false)]
    public async Task ListRosterAgents_ShouldFollowTheRoutingRule_WhenItWritesCanAcceptWork(
        AgentState state, UserStatus status, bool expected)
    {
        var agent = _factory.SeedAgent("Target", state, status);
        using var client = SupervisorClient();

        var item = ItemOf(await ReadBodyAsync(client), agent.AgentId.Value);

        item["state"]!.GetValue<string>().Should().Be(state.ToString());
        item["canAcceptWork"]!.GetValue<bool>().Should().Be(expected);
    }

    [Fact]
    public async Task ListRosterAgents_ShouldLookUpTheAccountStatusOnce_WhenTheTenantHasFiftyAgents()
    {
        var seeded = Enumerable.Range(0, 50).Select(i => _factory.SeedAgent($"Agent {i:D2}")).ToList();
        using var client = SupervisorClient();

        var body = await ReadBodyAsync(client);

        IntOf(body, "totalCount").Should().Be(50);
        var lookup = _factory.LookupsOf(seeded[0].UserId).Should().ContainSingle().Subject;
        lookup.Should().BeEquivalentTo(seeded.Select(agent => agent.UserId), "one call answers for the whole set");
    }

    // ─── "The roster SHALL page, order and search like the transfer-target routes" ───

    [Theory]
    [InlineData("pageSize=5000", 200)]
    [InlineData("pageSize=201", 200)]
    [InlineData("pageSize=0", 1)]
    [InlineData("pageSize=-7", 1)]
    public async Task ListRosterAgents_ShouldClampThePageSize_WhenItIsOutOfRange(string query, int expected)
    {
        using var client = SupervisorClient();

        var body = await ReadBodyAsync(client, $"{Route}?{query}");

        IntOf(body, "pageSize").Should().Be(expected);
    }

    [Fact]
    public async Task ListRosterAgents_ShouldApplyTheDefaults_WhenTheCallerSendsNoQuery()
    {
        _factory.SeedAgent("One");
        using var client = SupervisorClient();

        var body = await ReadBodyAsync(client, $"{Route}?page=0");

        IntOf(body, "page").Should().Be(1);
        IntOf(body, "pageSize").Should().Be(100);
        body["items"]!.AsArray().Should().ContainSingle();
    }

    [Fact]
    public async Task ListRosterAgents_ShouldBreakATieOnTheId_WhenTwoAgentsShareADisplayName()
    {
        _factory.SeedAgent("Ana", id: "agent-b");
        _factory.SeedAgent("Ana", id: "agent-a");
        using var client = SupervisorClient();

        var first = await ReadBodyAsync(client);
        var second = await ReadBodyAsync(client);
        var paged = await ReadBodyAsync(client, $"{Route}?page=2&pageSize=1");

        ItemsOf(first, "id").Should().Equal("agent-a", "agent-b");
        ItemsOf(second, "id").Should().Equal("agent-a", "agent-b");
        ItemsOf(paged, "id").Should().Equal("agent-b");
    }

    [Fact]
    public async Task ListRosterAgents_ShouldOrderByDisplayNameIgnoringCase_WhenNamesDifferInCase()
    {
        _factory.SeedAgent("gamma");
        _factory.SeedAgent("Beta");
        _factory.SeedAgent("alpha");
        using var client = SupervisorClient();

        var body = await ReadBodyAsync(client);

        ItemsOf(body, "displayName").Should().Equal("alpha", "Beta", "gamma");
    }

    [Fact]
    public async Task ListRosterAgents_ShouldMatchAnyPartOfTheName_WhenASearchIsSent()
    {
        _factory.SeedAgent("Ana Ruiz");
        _factory.SeedAgent("Juana Paz");
        _factory.SeedAgent("Luis Gil");
        using var client = SupervisorClient();

        var body = await ReadBodyAsync(client, $"{Route}?search=ana");

        ItemsOf(body, "displayName").Should().Equal("Ana Ruiz", "Juana Paz");
        IntOf(body, "totalCount").Should().Be(2);
    }

    // ─── "Platform SHALL record when an agent's state last changed" ───────────

    [Fact]
    public async Task ListRosterAgents_ShouldShowTheNewStateTime_WhenTheAgentChangesStateThroughItsOwnRoute()
    {
        var (user, agent) = _factory.NewAgent("mover");
        using var supervisor = SupervisorClient();
        var created = ItemOf(await ReadBodyAsync(supervisor), agent.AgentId.Value)["stateChangedAt"]!
            .GetValue<DateTimeOffset>();
        using var self = _factory.ClientFor(user);
        var before = DateTimeOffset.UtcNow;

        var put = await self.PutAsync("/api/v1/agents/me/state", JsonContent.Create(new { state = "Break" }));
        var after = DateTimeOffset.UtcNow;

        put.StatusCode.Should().Be(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());
        var item = ItemOf(await ReadBodyAsync(supervisor), agent.AgentId.Value);
        item["state"]!.GetValue<string>().Should().Be("Break");
        var changed = item["stateChangedAt"]!.GetValue<DateTimeOffset>();
        changed.Should().NotBe(created);
        changed.Should().BeOnOrAfter(before).And.BeOnOrBefore(after);
    }

    [Fact]
    public async Task ListRosterAgents_ShouldKeepTheStateTime_WhenAnAdministratorRenamesTheAgent()
    {
        var agent = _factory.SeedAgent("Old name");
        using var supervisor = SupervisorClient();
        var before = ItemOf(await ReadBodyAsync(supervisor), agent.AgentId.Value)["stateChangedAt"]!
            .GetValue<DateTimeOffset>();
        using var admin = _factory.ClientFor(_factory.NewUser(UserRole.Admin, "admin"));

        var put = await admin.PutAsJsonAsync($"/api/v1/admin/agents/{agent.AgentId.Value}", new { displayName = "New name" });

        put.IsSuccessStatusCode.Should().BeTrue(await put.Content.ReadAsStringAsync());
        var item = ItemOf(await ReadBodyAsync(supervisor), agent.AgentId.Value);
        item["displayName"]!.GetValue<string>().Should().Be("New name");
        item["stateChangedAt"]!.GetValue<DateTimeOffset>().Should().Be(before);
    }
}
