using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Verbara.Sdk.Ami.Connection;
using Verbara.Sdk.Pro.Cluster;
using Verbara.Sdk.Pro.Cluster.Registry;
using Verbara.Sdk.Pro.Cluster.Transport;

namespace Verbara.Platform.Api.Tests;

/// <summary>
/// #530 point 3: <c>PUT</c> and <c>DELETE /management/cluster/nodes/{nodeId}</c> over a real <see cref="ClusterManager"/>
/// and Pro's <see cref="InMemoryClusterTransport"/>. A row seeded straight into the transport is absent from the
/// manager's status view (the manager is not started here, so its registry caches nothing), which is the state of a
/// drained node whose owner replica is gone and which this replica never saw.
/// </summary>
public sealed class ManagementClusterUnservedNodeTests : IClassFixture<ManagementClusterUnservedNodeTests.Fixture>
{
    private const string LivePeer = "peer-live";
    private const string GonePeer = "peer-gone";

    private readonly Fixture _fixture;
    private readonly HttpClient _client;

    public ManagementClusterUnservedNodeTests(Fixture fixture)
    {
        _fixture = fixture;
        _client = fixture.Client;
    }

    // ─── unserved Draining and Offline rows ──────────────────────────────────

    [Theory]
    [InlineData(NodeState.Offline, GonePeer)]
    [InlineData(NodeState.Offline, null)]
    [InlineData(NodeState.Draining, GonePeer)]
    [InlineData(NodeState.Draining, null)]
    public async Task UpdateNode_ShouldPersistTheFields_WhenTheRowIsUnservedDrainingOrOffline(NodeState state, string? owner)
    {
        var nodeId = await SeedRowAsync(state, owner);

        var response = await PutAsync(nodeId, new { weight = 2.5, priorityTier = 3, maxCapacity = 42, tags = new Dictionary<string, string> { ["zone"] = "b" } });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        body.RootElement.GetProperty("nodeId").GetString().Should().Be(nodeId);
        body.RootElement.GetProperty("state").GetString().Should().Be(state.ToString().ToLowerInvariant());
        body.RootElement.GetProperty("weight").GetDouble().Should().Be(2.5);
        body.RootElement.GetProperty("priorityTier").GetInt32().Should().Be(3);
        body.RootElement.GetProperty("maxCapacity").GetInt32().Should().Be(42);

        var row = await RowAsync(nodeId);
        row.Should().NotBeNull();
        row!.Weight.Should().Be(2.5);
        row.PriorityTier.Should().Be(3);
        row.MaxCapacity.Should().Be(42);
        row.Tags.Should().Equal(new Dictionary<string, string> { ["zone"] = "b" });
        row.State.Should().Be(state, "an update writes the routing fields only");
        row.OwnerInstanceId.Should().Be(owner);
    }

    [Theory]
    [InlineData(GonePeer)]
    [InlineData(null)]
    public async Task DeleteNode_ShouldRemoveTheRow_WhenTheRowIsUnservedAndOffline(string? owner)
    {
        var nodeId = await SeedRowAsync(NodeState.Offline, owner);

        var response = await _client.DeleteAsync(NodeUrl(nodeId));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await RowAsync(nodeId)).Should().BeNull();
    }

    [Theory]
    [InlineData(GonePeer)]
    [InlineData(null)]
    public async Task DeleteNode_ShouldReturn400AndKeepTheRow_WhenTheRowIsUnservedAndDraining(string? owner)
    {
        var nodeId = await SeedRowAsync(NodeState.Draining, owner);

        var response = await _client.DeleteAsync(NodeUrl(nodeId));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await RowAsync(nodeId)).Should().NotBeNull();
    }

    // ─── 404: other states, rows a live peer owns, missing rows ──────────────

    [Theory]
    [InlineData(NodeState.Unknown, GonePeer)]
    [InlineData(NodeState.Unknown, null)]
    [InlineData(NodeState.Unhealthy, GonePeer)]
    [InlineData(NodeState.Healthy, GonePeer)]
    [InlineData(NodeState.Degraded, GonePeer)]
    public async Task UpdateAndDeleteNode_ShouldReturn404AndLeaveTheRow_WhenTheUnservedRowIsNeitherDrainingNorOffline(NodeState state, string? owner)
    {
        var nodeId = await SeedRowAsync(state, owner);

        (await PutAsync(nodeId, new { weight = 9.0 })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _client.DeleteAsync(NodeUrl(nodeId))).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var row = await RowAsync(nodeId);
        row.Should().NotBeNull();
        row!.Weight.Should().Be(1.0);
    }

    [Theory]
    [InlineData(NodeState.Offline)]
    [InlineData(NodeState.Draining)]
    public async Task UpdateAndDeleteNode_ShouldReturn404AndLeaveTheRow_WhenALivePeerOwnsTheRow(NodeState state)
    {
        var nodeId = await SeedRowAsync(state, LivePeer);

        (await PutAsync(nodeId, new { weight = 9.0 })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _client.DeleteAsync(NodeUrl(nodeId))).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var row = await RowAsync(nodeId);
        row.Should().NotBeNull();
        row!.Weight.Should().Be(1.0);
    }

    [Fact]
    public async Task UpdateAndDeleteNode_ShouldReturn404_WhenNoRowExists()
    {
        var nodeId = NewNodeId();

        (await PutAsync(nodeId, new { weight = 2.0 })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _client.DeleteAsync(NodeUrl(nodeId))).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // ─── nodes in the status view keep today's behaviour ─────────────────────

    [Fact]
    public async Task UpdateNode_ShouldUpdateTheNode_WhenTheStatusViewListsIt()
    {
        var node = await RegisterInStatusViewAsync(NodeState.Healthy);

        var response = await PutAsync(node.NodeId, new { weight = 4.0 });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        node.Weight.Should().Be(4.0);
        (await RowAsync(node.NodeId))!.Weight.Should().Be(4.0);
    }

    [Theory]
    [InlineData(NodeState.Healthy)]
    [InlineData(NodeState.Draining)]
    public async Task DeleteNode_ShouldReturn400_WhenTheStatusViewListsItHealthyOrDraining(NodeState state)
    {
        var node = await RegisterInStatusViewAsync(state);

        var response = await _client.DeleteAsync(NodeUrl(node.NodeId));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await RowAsync(node.NodeId)).Should().NotBeNull();
    }

    [Fact]
    public async Task DeleteNode_ShouldRemoveTheNode_WhenTheStatusViewListsItOffline()
    {
        var node = await RegisterInStatusViewAsync(NodeState.Offline);

        var response = await _client.DeleteAsync(NodeUrl(node.NodeId));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await RowAsync(node.NodeId)).Should().BeNull();
        _fixture.Manager.GetStatus().Nodes.Should().NotContain(n => n.NodeId == node.NodeId);
    }

    // ─── helpers ─────────────────────────────────────────────────────────────

    private static string NewNodeId() => $"node-{Guid.NewGuid():N}";

    private static string NodeUrl(string nodeId) => $"/api/management/cluster/nodes/{nodeId}";

    private async Task<HttpResponseMessage> PutAsync(string nodeId, object body) =>
        await _client.PutAsJsonAsync(NodeUrl(nodeId), body);

    private Task<ClusterNode?> RowAsync(string nodeId) => _fixture.RowAsync(nodeId);

    private Task<string> SeedRowAsync(NodeState state, string? owner) => _fixture.SeedRowAsync(state, owner);

    private async Task<ClusterNode> RegisterInStatusViewAsync(NodeState state)
    {
        var node = await _fixture.Manager.Registry.RegisterNodeAsync(
            NewNodeId(), new AmiConnectionOptions { Hostname = "served.invalid", Username = "u", Password = "p" });
        node.State = state; // the cached node itself; no pass runs here, so nothing else writes it

        _fixture.Manager.GetStatus().Nodes.Should().Contain(n => n.NodeId == node.NodeId, "the precondition: the status view lists the node");
        return node;
    }

    /// <summary>This replica heartbeats into the live set, as a started replica does.</summary>
    public sealed class Fixture : FixtureBase
    {
        protected override bool SelfLive => true;
    }

    /// <summary>
    /// One host for the class, over a transport the tests seed; a live peer heartbeats for the whole run, and this
    /// replica too when <see cref="SelfLive"/> holds.
    /// </summary>
    public abstract class FixtureBase : IAsyncLifetime, IDisposable
    {
        private readonly PlatformAdminApiFactory _factory = new();
        private WebApplicationFactory<Program>? _host;

        protected abstract bool SelfLive { get; }

        public InMemoryClusterTransport Transport { get; } = new();

        public HttpClient Client { get; private set; } = null!;

        public ClusterManager Manager { get; private set; } = null!;

        public async Task InitializeAsync()
        {
            _host = _factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ClusterTransportBase>();
                services.AddSingleton<ClusterTransportBase>(Transport);
            }));
            Client = PlatformAdminApiFactory.CreatePlatformAdminClient(_host);
            Manager = _host.Services.GetRequiredService<ClusterManager>();

            await HeartbeatAsync(LivePeer);
            if (SelfLive)
                await HeartbeatAsync(Manager.GetStatus().InstanceId);
        }

        public async Task<ClusterNode?> RowAsync(string nodeId) =>
            (await Transport.GetNodesAsync()).FirstOrDefault(n => n.NodeId == nodeId);

        /// <summary>A stored row this replica does not serve: written to the transport only, never to the registry.</summary>
        public async Task<string> SeedRowAsync(NodeState state, string? owner)
        {
            var nodeId = NewNodeId();
            await Transport.RegisterNodeAsync(new ClusterNode
            {
                NodeId = nodeId,
                AmiOptions = new AmiConnectionOptions { Hostname = "unserved.invalid", Username = "u", Password = "p" },
                State = state,
                OwnerInstanceId = owner,
            });

            Manager.GetStatus().Nodes.Should().NotContain(n => n.NodeId == nodeId, "the precondition: the status view lacks the node");
            return nodeId;
        }

        public async Task DisposeAsync()
        {
            Client.Dispose();
            if (_host is not null)
                await _host.DisposeAsync();
            await _factory.DisposeAsync();
        }

        public void Dispose()
        {
            Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (disposing)
                _factory.Dispose();
        }

        private ValueTask HeartbeatAsync(string instanceId) =>
            Transport.HeartbeatAsync(
                new InstanceInfo { InstanceId = instanceId, LastSeen = DateTimeOffset.UtcNow, OwnedNodeIds = [] },
                TimeSpan.FromHours(1));
    }

    /// <summary>This replica is absent from the live set: a replica that cannot see itself judges no ownership.</summary>
    public sealed class SelfAbsentFixture : FixtureBase
    {
        protected override bool SelfLive => false;
    }
}

/// <summary>
/// #530 point 3, the self-liveness rule: with this replica absent from the live set the fallback reaches no row, as
/// Pro's reconciliation pass and boot claim refuse to judge ownership from such a read.
/// </summary>
public sealed class ManagementClusterUnservedNodeSelfAbsentTests
    : IClassFixture<ManagementClusterUnservedNodeTests.SelfAbsentFixture>
{
    private readonly ManagementClusterUnservedNodeTests.SelfAbsentFixture _fixture;

    public ManagementClusterUnservedNodeSelfAbsentTests(ManagementClusterUnservedNodeTests.SelfAbsentFixture fixture) =>
        _fixture = fixture;

    [Theory]
    [InlineData(NodeState.Offline, "peer-gone")]
    [InlineData(NodeState.Offline, null)]
    [InlineData(NodeState.Draining, "peer-gone")]
    public async Task UpdateAndDeleteNode_ShouldReturn404AndLeaveTheRow_WhenThisReplicaIsNotInTheLiveSet(NodeState state, string? owner)
    {
        _fixture.Manager.GetStatus().InstanceId.Should().NotBeNullOrEmpty();
        var nodeId = await _fixture.SeedRowAsync(state, owner);
        var url = $"/api/management/cluster/nodes/{nodeId}";

        (await _fixture.Client.PutAsJsonAsync(url, new { weight = 9.0 })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _fixture.Client.DeleteAsync(url)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var row = await _fixture.RowAsync(nodeId);
        row.Should().NotBeNull();
        row!.Weight.Should().Be(1.0);
    }
}
