using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Verbara.Platform.Api.Tests.Cluster;
using Verbara.Sdk.Ami.Connection;
using Verbara.Sdk.Pro.Cluster;
using Verbara.Sdk.Pro.Cluster.Registry;
using Verbara.Sdk.Pro.Cluster.Transport;

namespace Verbara.Platform.Api.Tests;

/// <summary>
/// #530 point 2: <c>POST /management/cluster/nodes</c> over a real <see cref="ClusterManager"/>, Pro's
/// <see cref="InMemoryClusterTransport"/> and the fake Asterisk nodes of <see cref="FakeAmiConnectionFactory"/>. An add
/// for a node whose stored row a live peer owns merges the request into the row, connects the node here and leaves it a
/// warm standby, so the answering replica's status view lacks it: the answer is 202, with the node as its body.
/// </summary>
public sealed class ManagementClusterCreateNodeTests : IClassFixture<ManagementClusterCreateNodeTests.Fixture>
{
    private const string LivePeer = "peer-live";
    private const string NodesUrl = "/api/management/cluster/nodes";

    private readonly Fixture _fixture;

    public ManagementClusterCreateNodeTests(Fixture fixture) => _fixture = fixture;

    [Fact]
    public async Task CreateNode_ShouldReturn202WithTheNode_WhenALivePeerOwnsTheStoredRow()
    {
        var nodeId = NewNodeId();
        await _fixture.Transport.RegisterNodeAsync(new ClusterNode
        {
            NodeId = nodeId,
            AmiOptions = new AmiConnectionOptions { Hostname = "standby.invalid", Username = "u", Password = "p" },
            State = NodeState.Healthy,
            OwnerInstanceId = LivePeer,
        });

        var response = await PostAsync(nodeId, "standby.invalid", weight: 2.5, priorityTier: 3, maxCapacity: 42);

        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        response.Headers.Location.Should().Be(new Uri($"/management/cluster/nodes/{nodeId}", UriKind.Relative));
        AssertNodeBody(await response.Content.ReadAsStringAsync(), nodeId);

        _fixture.Manager.GetStatus().Nodes.Should().NotContain(n => n.NodeId == nodeId, "the precondition: the node is a warm standby here");
        var row = (await _fixture.Transport.GetNodesAsync()).Single(n => n.NodeId == nodeId);
        row.OwnerInstanceId.Should().Be(LivePeer, "the live peer keeps the node");
        row.Weight.Should().Be(2.5);
    }

    [Fact]
    public async Task CreateNode_ShouldReturn201WithTheNode_WhenNoRowExists()
    {
        var nodeId = NewNodeId();

        var response = await PostAsync(nodeId, "fresh.invalid", weight: 2.5, priorityTier: 3, maxCapacity: 42);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        response.Headers.Location.Should().Be(new Uri($"/management/cluster/nodes/{nodeId}", UriKind.Relative));
        AssertNodeBody(await response.Content.ReadAsStringAsync(), nodeId);
        _fixture.Manager.GetStatus().Nodes.Should().Contain(n => n.NodeId == nodeId);
    }

    private static void AssertNodeBody(string json, string nodeId)
    {
        json.Should().NotBeNullOrWhiteSpace("the add did its work, so the answer carries the node");
        using var body = JsonDocument.Parse(json);
        body.RootElement.GetProperty("nodeId").GetString().Should().Be(nodeId);
        body.RootElement.GetProperty("weight").GetDouble().Should().Be(2.5);
        body.RootElement.GetProperty("priorityTier").GetInt32().Should().Be(3);
        body.RootElement.GetProperty("maxCapacity").GetInt32().Should().Be(42);
    }

    private Task<HttpResponseMessage> PostAsync(string nodeId, string hostname, double weight, int priorityTier, int maxCapacity) =>
        _fixture.Client.PostAsJsonAsync(NodesUrl, new
        {
            nodeId,
            amiHostname = hostname,
            amiPort = 5038,
            amiUsername = "u",
            amiPassword = "p",
            weight,
            priorityTier,
            maxCapacity,
        });

    private static string NewNodeId() => $"node-{Guid.NewGuid():N}";

    /// <summary>
    /// One host for the class, over a transport the tests seed and the fake AMI connection factory; a live peer and this
    /// replica heartbeat into the live set for the whole run.
    /// </summary>
    public sealed class Fixture : IAsyncLifetime, IDisposable
    {
        private readonly PlatformAdminApiFactory _factory = new();
        private WebApplicationFactory<Program>? _host;

        public InMemoryClusterTransport Transport { get; } = new();

        internal FakeAmiConnectionFactory Asterisk { get; } = new();

        public HttpClient Client { get; private set; } = null!;

        public ClusterManager Manager { get; private set; } = null!;

        public async Task InitializeAsync()
        {
            _host = _factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ClusterTransportBase>();
                services.AddSingleton<ClusterTransportBase>(Transport);
                services.RemoveAll<IAmiConnectionFactory>();
                services.AddSingleton<IAmiConnectionFactory>(Asterisk);
            }));
            Client = PlatformAdminApiFactory.CreatePlatformAdminClient(_host);
            Manager = _host.Services.GetRequiredService<ClusterManager>();

            await HeartbeatAsync(LivePeer);
            await HeartbeatAsync(Manager.GetStatus().InstanceId);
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
            _factory.Dispose();
            GC.SuppressFinalize(this);
        }

        private ValueTask HeartbeatAsync(string instanceId) =>
            Transport.HeartbeatAsync(
                new InstanceInfo { InstanceId = instanceId, LastSeen = DateTimeOffset.UtcNow, OwnedNodeIds = [] },
                TimeSpan.FromHours(1));
    }
}
