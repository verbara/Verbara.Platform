using System.Net;
using System.Reactive.Subjects;
using System.Text.Json.Nodes;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using FluentAssertions.Execution;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NSubstitute;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Pro.EventStore;
using Verbara.Sdk.Sessions;
using Verbara.Sdk.Sessions.Manager;

namespace Verbara.Platform.Api.Tests.EventStore;

/// <summary>
/// call-records-name-the-queue-agent (design D4; task 1.3): an answered queue call's record names the Platform agent
/// whose member interface took it. The real Api <c>Program</c> as the event store's writer, with its Postgres event store
/// and Pro's projector over a Testcontainers Postgres, observes two queue calls: one taken by a Platform agent's member
/// interface (<c>PJSIP/{tenant}-agent-{id}</c>) with no agent id from the Sdk, and one taken by a <c>Local</c> member
/// whose agent the Sdk names. The stored records and the CDR list's <c>?agent=</c> filter read what the projection wrote.
/// </summary>
public sealed class CallRecordAgentThroughProjectionTests : IAsyncLifetime
{
    private const string TenantId = "tenant-queue-agent";
    private const string ServerId = "srv-queue-agent";
    private const string QueueName = "sales";
    private const string PlatformAgentId = "9a0abfcbd0884569840553dcbf342759";
    private const string SdkAgentId = "1001";
    private const string FirstVisitAgentId = "3c4d5e6f708192a3b4c5d6e7f8091a2b";
    private const string SecondVisitAgentId = "7e8f90a1b2c3d4e5f60718293a4b5c6d";
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(15);
    private static readonly DateTimeOffset BaseTime = DateTimeOffset.UtcNow.AddMinutes(-1);

    private IContainer? _postgres;

    [Fact]
    public async Task CallRecord_ShouldNameThePlatformAgent_WhenAQueueCallIsAnsweredByItsMemberInterface()
    {
        using var source = new Subject<SessionDomainEvent>();
        var platformMember = new CallSession(Guid.NewGuid().ToString("N"), "1762430400.501", ServerId, CallDirection.Inbound)
        {
            TenantId = TenantId,
            QueueName = QueueName,
            AgentInterface = $"PJSIP/{TenantId}-agent-{PlatformAgentId}",
        };
        var localMember = new CallSession(Guid.NewGuid().ToString("N"), "1762430400.502", ServerId, CallDirection.Inbound)
        {
            TenantId = TenantId,
            QueueName = QueueName,
            AgentId = SdkAgentId,
            AgentInterface = $"Local/{SdkAgentId}@from-queue/n",
        };
        var sessionManager = Substitute.For<ICallSessionManager>();
        sessionManager.Events.Returns(source);
        foreach (var session in new[] { platformMember, localMember })
        {
            sessionManager.GetById(session.SessionId).Returns(session);
            sessionManager.GetByLinkedId(session.LinkedId).Returns(session);
        }

        using var host = new EventStoreReplicaFactory(
            ConnectionString("analytics"), ConnectionString("cluster"), sessionManager,
            new FakeVoiceLeader("replica-queue-agent", isLeader: false), postgresEventStore: true)
        {
            ApiKeyTenantId = TenantId,
        };
        await HoldVoiceLeaseAsync(host);
        var subscriber = host.Services.GetRequiredService<EventStoreSubscriber>();
        await subscriber.StartAsync(CancellationToken.None);
        try
        {
            RaiseQueueCall(source, platformMember.SessionId, sdkAgentId: null, agentInterface: platformMember.AgentInterface, offsetSeconds: 0);
            RaiseQueueCall(source, localMember.SessionId, sdkAgentId: SdkAgentId, agentInterface: localMember.AgentInterface, offsetSeconds: 1);

            var store = host.Services.GetRequiredService<ICompletedSessionStore>();
            var platformRecord = await WaitForRecordAsync(store, platformMember.SessionId);
            var localRecord = await WaitForRecordAsync(store, localMember.SessionId);
            localRecord.AgentInterface.Should().Be($"Local/{SdkAgentId}@from-queue/n", "precondition: the resolver was handed an interface outside Platform's scheme");
            localRecord.AgentId.Should().Be(SdkAgentId,
                "an interface outside Platform's scheme keeps the agent the Sdk recorded");
            platformRecord.AgentId.Should().Be(PlatformAgentId,
                "the record of a queue call taken by a Platform agent's member interface names that agent");

            using var client = host.CreateAuthenticatedClient();
            var list = await GetJsonAsync(client, $"/api/v1/analytics/cdr?agent={PlatformAgentId}");
            var sessionIds = list["data"]!.AsArray().Select(r => r!["sessionId"]!.GetValue<string>()).ToList();
            sessionIds.Should().Equal([platformMember.SessionId],
                "the CDR list's agent filter finds the queue call the Platform agent took, and only it");
        }
        finally
        {
            await subscriber.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// sdk-2-11-0-pin-cascade L5 (design DD-6; task 4.4): a queue call answered by agent a1, then, after a transfer back
    /// to a queue, by agent a2, then returned through a connection that names no queue, no interface and no agent (the
    /// session then naming no member). Pro's anchor is the last connection that names a queue, an interface or an agent
    /// (Pro child design D-3), so the record names a2 and the CDR list's <c>?agent=</c> filter finds the call. Each
    /// member connection is app_queue's report of its visit: the queue and the interface, with no positional agent id.
    /// </summary>
    [Fact]
    public async Task CallRecord_ShouldNameTheAnchorsAgent_WhenATwoVisitQueueCallReturnsWithoutAMember()
    {
        await AssertTwoVisitCallNamesSecondAgentAsync(memberlessReturn: true, "1762430400.511");
    }

    /// <summary>
    /// sdk-2-11-0-pin-cascade L5 pin (scenario "A call taken in two queue visits names its anchor's agent"; task 4.4): a
    /// queue call answered by agent a1 and then, after a transfer back to a queue, by agent a2, with no return after it.
    /// The record names a2 and the CDR list's <c>?agent=</c> filter finds the call. Each member connection names the queue
    /// and the interface with no positional agent id, so the record can name a2 only through Platform's resolver.
    /// </summary>
    [Fact]
    public async Task CallRecord_ShouldNameTheSecondVisitsAgent_WhenAQueueCallIsTakenInTwoVisits()
    {
        await AssertTwoVisitCallNamesSecondAgentAsync(memberlessReturn: false, "1762430400.512");
    }

    private async Task AssertTwoVisitCallNamesSecondAgentAsync(bool memberlessReturn, string linkedId)
    {
        using var source = new Subject<SessionDomainEvent>();
        var call = new CallSession(Guid.NewGuid().ToString("N"), linkedId, ServerId, CallDirection.Inbound)
        {
            TenantId = TenantId,
            QueueName = QueueName,
        };
        var sessionManager = Substitute.For<ICallSessionManager>();
        sessionManager.Events.Returns(source);
        sessionManager.GetById(call.SessionId).Returns(call);
        sessionManager.GetByLinkedId(call.LinkedId).Returns(call);

        using var host = new EventStoreReplicaFactory(
            ConnectionString("analytics"), ConnectionString("cluster"), sessionManager,
            new FakeVoiceLeader("replica-queue-agent", isLeader: false), postgresEventStore: true)
        {
            ApiKeyTenantId = TenantId,
        };
        await HoldVoiceLeaseAsync(host);
        var subscriber = host.Services.GetRequiredService<EventStoreSubscriber>();
        await subscriber.StartAsync(CancellationToken.None);
        try
        {
            RaiseTwoVisitQueueCall(source, call, memberlessReturn);

            var store = host.Services.GetRequiredService<ICompletedSessionStore>();
            var record = await WaitForRecordAsync(store, call.SessionId);
            using var client = host.CreateAuthenticatedClient();
            var list = await GetJsonAsync(client, $"/api/v1/analytics/cdr?agent={SecondVisitAgentId}");
            var sessionIds = list["data"]!.AsArray().Select(r => r!["sessionId"]!.GetValue<string>()).ToList();

            using var scope = new AssertionScope();
            record.AgentId.Should().Be(SecondVisitAgentId,
                "the record names the agent of its anchor connection, the second visit's member, never the first's");
            sessionIds.Should().Equal([call.SessionId],
                "the CDR list's agent filter finds the call under the anchor connection's agent");
        }
        finally
        {
            await subscriber.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// Raises a queue call answered in two visits, a1's then a2's, each <see cref="CallConnectedEvent"/> naming the queue
    /// and the member interface with a <see langword="null"/> positional agent id, as app_queue's report announces a visit
    /// (Sdk <c>v2.11.0</c> <c>CallSessionManager.cs:2370</c>); the session records the member of the connection being
    /// announced before it is delivered. With <paramref name="memberlessReturn"/>, a last connection names no queue, no
    /// interface and no agent, and the session then names no member.
    /// </summary>
    private static void RaiseTwoVisitQueueCall(Subject<SessionDomainEvent> source, CallSession call, bool memberlessReturn)
    {
        var start = BaseTime.AddSeconds(2);
        source.OnNext(new CallStartedEvent(call.SessionId, ServerId, start, CallDirection.Inbound, "5551234"));
        foreach (var (agentId, atSeconds, waitSeconds) in new[] { (FirstVisitAgentId, 5, 5), (SecondVisitAgentId, 15, 3) })
        {
            var member = $"PJSIP/{TenantId}-agent-{agentId}";
            call.AgentInterface = member;
            source.OnNext(new CallConnectedEvent(
                call.SessionId, ServerId, start.AddSeconds(atSeconds), null, QueueName, TimeSpan.FromSeconds(waitSeconds))
            {
                AgentInterface = member,
            });
        }

        if (memberlessReturn)
        {
            call.AgentInterface = null;
            source.OnNext(new CallConnectedEvent(
                call.SessionId, ServerId, start.AddSeconds(25), null, null, TimeSpan.Zero));
        }

        source.OnNext(new CallEndedEvent(
            call.SessionId, ServerId, start.AddSeconds(40), HangupCause.NormalClearing, TimeSpan.FromSeconds(40), null));
    }

    async Task IAsyncLifetime.InitializeAsync()
    {
        _postgres = new ContainerBuilder("postgres:16-alpine")
            .WithEnvironment("POSTGRES_PASSWORD", "postgres")
            .WithEnvironment("POSTGRES_DB", "postgres")
            .WithPortBinding(5432, true)
            .WithWaitStrategy(Wait.ForUnixContainer()
                .UntilCommandIsCompleted("pg_isready", "-U", "postgres", "-h", "127.0.0.1"))
            .Build();
        await _postgres.StartAsync();
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        if (_postgres is not null)
            await _postgres.DisposeAsync();
    }

    /// <summary>
    /// Makes the replica the event store's writer: the lease row its fence reads, owned by its InstanceId, then its
    /// leader election's answer. The real election is a hosted service the test host strips.
    /// </summary>
    private async Task HoldVoiceLeaseAsync(EventStoreReplicaFactory host)
    {
        _ = host.Services; // builds the host, so the cluster schema its registration migrates exists
        await using var dataSource = NpgsqlDataSource.Create(ConnectionString("lease"));
        await Verbara.Sdk.Cluster.Postgres.Migrations.MigrationRunner.EnsureSchemaAsync(
            dataSource, NullLogger.Instance, CancellationToken.None);
        await using var command = dataSource.CreateCommand("""
            INSERT INTO cluster_distributed_lock (resource, owner, expires_at)
            VALUES (@resource, @owner, now() + interval '5 minutes')
            ON CONFLICT (resource) DO UPDATE SET owner = EXCLUDED.owner, expires_at = EXCLUDED.expires_at
            """);
        command.Parameters.AddWithValue("resource", Verbara.Platform.Api.Services.VoiceLeaderResources.AmiOwner);
        command.Parameters.AddWithValue("owner", host.VoiceLeader!.InstanceId);
        await command.ExecuteNonQueryAsync();
        host.VoiceLeader.IsLeader = true;
    }

    private static void RaiseQueueCall(
        Subject<SessionDomainEvent> source, string sessionId, string? sdkAgentId, string? agentInterface, int offsetSeconds)
    {
        var start = BaseTime.AddSeconds(offsetSeconds);
        source.OnNext(new CallStartedEvent(sessionId, ServerId, start, CallDirection.Inbound, "5551234"));
        source.OnNext(new CallConnectedEvent(
            sessionId, ServerId, start.AddSeconds(5), sdkAgentId, QueueName, TimeSpan.FromSeconds(5)) { AgentInterface = agentInterface });
        source.OnNext(new CallEndedEvent(
            sessionId, ServerId, start.AddSeconds(30), HangupCause.NormalClearing, TimeSpan.FromSeconds(30), null));
    }

    private static async Task<CompletedSessionRow> WaitForRecordAsync(ICompletedSessionStore store, string sessionId)
    {
        var deadline = DateTimeOffset.UtcNow + Settle;
        while (true)
        {
            var row = await store.GetAsync(TenantId, sessionId, CancellationToken.None);
            if (row is not null)
                return row;
            if (DateTimeOffset.UtcNow >= deadline)
                throw new InvalidOperationException($"The record of {sessionId} was not written within {Settle}.");
            await Task.Delay(100); // fence-allow: LOOP-DRIVER — poll pacing until the writer's projection commits the record
        }
    }

    private static async Task<JsonObject> GetJsonAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
    }

    private string ConnectionString(string role) =>
        $"Host={_postgres!.Hostname};Port={_postgres.GetMappedPublicPort(5432)};" +
        $"Database=postgres;Username=postgres;Password=postgres;Application Name=eventstore-queue-agent-{role}";
}
