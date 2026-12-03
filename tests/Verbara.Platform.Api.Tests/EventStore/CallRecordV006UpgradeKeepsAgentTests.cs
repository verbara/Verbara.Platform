using System.Net;
using System.Reactive.Subjects;
using System.Text.Json.Nodes;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using FluentAssertions.Execution;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NpgsqlTypes;
using NSubstitute;
using Verbara.Sdk.Pro.EventStore;
using Verbara.Sdk.Pro.EventStore.Postgres;
using Verbara.Sdk.Pro.Storage.Common;
using Verbara.Sdk.Sessions;
using Verbara.Sdk.Sessions.Manager;

namespace Verbara.Platform.Api.Tests.EventStore;

/// <summary>
/// sdk-2-11-0-pin-cascade (spec <c>call-record-writing</c> MODIFIED, "A record written before Pro 2.34.0-pro SHALL keep the
/// agent it was written with", scenario "… the upgrade does not rewrite it"; task 4.4, section "Task 4.4: the V006 upgrade
/// pin"): records written over a V005 database keep their agent, their interface and every other field when the host of
/// the new package runs V006 over them. The V005 database is built before any host from the loaded package's own embedded
/// V001-V005 scripts, as the migrator applies one version (the script and its <c>_schema_eventstore</c> row in one
/// transaction), because a host on this package applies every embedded version, V006 included, at registration.
/// </summary>
public sealed class CallRecordV006UpgradeKeepsAgentTests : IAsyncLifetime
{
    private const string TenantId = "tenant-v006-upgrade";
    private const string ServerId = "srv-v006-upgrade";
    private const string QueueName = "support";
    private const string TrackingTable = "_schema_eventstore";
    private const string ResourcePrefix = "Verbara.Sdk.Pro.EventStore.Postgres.Migrations";
    private const string OlderAgentId = "1a2b3c4d5e6f708192a3b4c5d6e7f809";
    private const string ControlAgentId = "9f8e7d6c5b4a39281706f5e4d3c2b1a0";
    private const string ListenSlotInterface = $"PJSIP/{TenantId}-agent-sup-u1";
    private static readonly DateTimeOffset BaseTime =
        DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeSeconds());

    private IContainer? _postgres;

    [Fact]
    public async Task Upgrade_ShouldKeepAnOlderRecordsAgentAndFields_WhenV006RunsOverAV005Database()
    {
        await using var dataSource = NpgsqlDataSource.Create(ConnectionString("seed"));
        var migrations = typeof(PostgresSessionEventStore).Assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal) && n.EndsWith(".sql", StringComparison.Ordinal))
            .ToDictionary(SchemaMigrator.ExtractVersion);

        // 1. The V005 database, before any host: the tracking table, then V001 to V005 from the package's own resources.
        await ExecuteAsync(dataSource, $"""
            CREATE TABLE IF NOT EXISTS {TrackingTable} (
                version     INT PRIMARY KEY,
                applied_at  TIMESTAMPTZ NOT NULL DEFAULT NOW()
            )
            """);
        foreach (var version in migrations.Keys.Where(v => v <= 5).Order())
            await ApplyVersionAsync(dataSource, await ReadResourceAsync(migrations[version]), version);

        // 2. Older records, as v2.33.0-pro's writer binds them.
        var older = await InsertRecordAsync(dataSource, FullRecord("older", OlderAgentId, "1762430500.1"));
        var control = await InsertRecordAsync(dataSource, FullRecord("control", ControlAgentId, "1762430500.2"));
        var sparse = await InsertRecordAsync(dataSource, SparseRecord("1762430500.3"));
        var sessionIds = new[] { older, control, sparse };
        var saved = new Dictionary<string, (string Text, IReadOnlyList<string> Keys)>();
        foreach (var sessionId in sessionIds)
        {
            var text = await RowJsonAsync(dataSource, sessionId);
            saved[sessionId] = (text, KeysOf(text));
        }

        // 3. Premises, before the host is built.
        migrations.Keys.Order().Should().Equal([1, 3, 4, 5, 6],
            "premise U-P1: the package embeds V001, V003, V004, V005 and V006, so the host will apply V006");
        (await ScalarAsync<int>(dataSource, $"SELECT MAX(version) FROM {TrackingTable}")).Should().Be(5,
            "premise U-P2: the database is at V005 before the host");
        (await ColumnAsync(dataSource, "first_wait_time_ms")).Should().Be("<missing>",
            "premise U-P2: V005's completed_sessions has no first_wait_time_ms");
        (await ColumnAsync(dataSource, "first_wait_known")).Should().Be("<missing>",
            "premise U-P2: V005's completed_sessions has no first_wait_known");
        (await ScalarAsync<long>(dataSource, "SELECT COUNT(*) FROM completed_sessions")).Should().Be(3,
            "premise U-P2: the table holds exactly the three older records");

        // 4. The upgrade: the host's registration runs the real migrator over the V005 database.
        using var idle = new Subject<SessionDomainEvent>();
        var sessionManager = Substitute.For<ICallSessionManager>();
        sessionManager.Events.Returns(idle);
        using var host = new EventStoreReplicaFactory(
            ConnectionString("analytics"), ConnectionString("cluster"), sessionManager,
            new FakeVoiceLeader("replica-v006-upgrade", isLeader: false), postgresEventStore: true)
        {
            ApiKeyTenantId = TenantId,
        };
        await HoldVoiceLeaseAsync(host);

        (await ScalarAsync<int>(dataSource, $"SELECT MAX(version) FROM {TrackingTable}")).Should().Be(migrations.Keys.Max(),
            "premise U-P3: the host's migrator reached the highest embedded version");
        (await ScalarAsync<long>(dataSource, $"SELECT COUNT(*) FROM {TrackingTable} WHERE version = 6")).Should().Be(1,
            "premise U-P3: version 6 is recorded once");
        (await ColumnAsync(dataSource, "first_wait_time_ms")).Should().Be("bigint:YES:",
            "premise U-P4: V006 added first_wait_time_ms BIGINT NULL");
        (await ColumnAsync(dataSource, "first_wait_known")).Should().Be("boolean:NO:false",
            "premise U-P4: V006 added first_wait_known BOOLEAN NOT NULL DEFAULT false");

        var store = host.Services.GetRequiredService<ICompletedSessionStore>();
        using var client = host.CreateAuthenticatedClient();
        var olderRecord = await store.GetAsync(TenantId, older, CancellationToken.None);
        var controlRecord = await store.GetAsync(TenantId, control, CancellationToken.None);
        var sparseRecord = await store.GetAsync(TenantId, sparse, CancellationToken.None);
        var olderList = await CdrSessionIdsAsync(client, OlderAgentId);
        var controlList = await CdrSessionIdsAsync(client, ControlAgentId);
        var after = new Dictionary<string, (string Stripped, string Full)>();
        foreach (var sessionId in sessionIds)
            after[sessionId] = (await RowJsonAsync(dataSource, sessionId, stripV006: true), await RowJsonAsync(dataSource, sessionId));

        using var scope = new AssertionScope();

        // A-1: every existing field byte-equal, exactly V006's two keys added, reading null and false.
        foreach (var (sessionId, name) in new[] { (older, "older"), (control, "control"), (sparse, "sparse") })
        {
            after[sessionId].Stripped.Should().Be(saved[sessionId].Text,
                $"A-1: the {name} record's fields are byte-equal after V006");
            KeysOf(after[sessionId].Full).Should().Equal(
                saved[sessionId].Keys.Concat(["first_wait_known", "first_wait_time_ms"]).Order(StringComparer.Ordinal),
                $"A-1: V006 adds exactly first_wait_time_ms and first_wait_known to the {name} record");
            var full = JsonNode.Parse(after[sessionId].Full)!.AsObject();
            full["first_wait_time_ms"].Should().BeNull($"A-1: the {name} record's first_wait_time_ms reads null");
            (full["first_wait_known"]?.GetValue<bool>()).Should().Be(false, $"A-1: the {name} record's first_wait_known reads false");
        }

        // A-2: the store reads the agent each record was written with.
        olderRecord.Should().NotBeNull("A-2: the store reads the older record");
        controlRecord.Should().NotBeNull("A-2: the store reads the control");
        sparseRecord.Should().NotBeNull("A-2: the store reads the sparse record");
        (olderRecord?.AgentId).Should().Be(OlderAgentId, "A-2: the older record keeps the agent it was written with");
        (olderRecord?.AgentInterface).Should().Be(MemberInterface(OlderAgentId), "A-2: the older record keeps its interface");
        (olderRecord?.FirstWaitTimeMs).Should().BeNull("A-2: the older record has no first wait");
        (olderRecord?.FirstWaitKnown).Should().Be(false, "A-2: the older record predates the first-wait field");
        (controlRecord?.AgentId).Should().Be(ControlAgentId, "A-2: the control keeps the agent it was written with");
        (controlRecord?.AgentInterface).Should().Be(MemberInterface(ControlAgentId), "A-2: the control keeps its interface");
        (sparseRecord?.AgentId).Should().BeNull("A-2: the sparse record names no agent, and the upgrade does not name one");
        (sparseRecord?.AgentInterface).Should().Be(ListenSlotInterface, "A-2: the sparse record keeps its listen-slot interface");

        // A-3: the CDR list's agent filter finds each record under the agent it was written with.
        olderList.Should().Equal([older], "A-3: ?agent=a1 lists exactly the older record");
        controlList.Should().Equal([control], "A-3: ?agent=a2 lists exactly the control");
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

    private static string MemberInterface(string agentId) => $"PJSIP/{TenantId}-agent-{agentId}";

    /// <summary>One column of <c>completed_sessions</c>, in the order of Pro's <c>InsertRecordSql</c>.</summary>
    private sealed record Column(string Name, NpgsqlDbType Type, object? Value);

    /// <summary>A record with every column set to a non-null value.</summary>
    private static Column[] FullRecord(string name, string agentId, string linkedId)
    {
        var startedAt = BaseTime.AddMinutes(name == "older" ? -30 : -20);
        return Record(
            agentId: agentId, agentInterface: MemberInterface(agentId), linkedId: linkedId, startedAt: startedAt,
            callerIdNum: "5551234", callerIdName: $"Caller {name}", context: "from-trunk", extension: "100",
            talkTimeMs: 25_000L, waitTimeMs: 5_000L, hangupCause: (short)16, recordingName: $"rec-{name}.wav",
            transferredTo: "Local/200@from-internal", transferType: (short)1, linkedSessionId: $"linked-{name}",
            hangupSource: (short)1, wrapUpDurationMs: 4_000L, metadataJson: """{"k":"v"}""", callIndex: (short)0,
            partialCause: "leader_change");
    }

    /// <summary>
    /// The shape v2.33.0-pro's writer gives a queue call answered by a member that names no agent of the tenant: no agent,
    /// a listen-slot interface, and every column its binder writes as <c>DBNull</c> when unset left null.
    /// </summary>
    private static Column[] SparseRecord(string linkedId) =>
        Record(
            agentId: null, agentInterface: ListenSlotInterface, linkedId: linkedId, startedAt: BaseTime.AddMinutes(-10),
            callerIdNum: null, callerIdName: null, context: null, extension: null, talkTimeMs: null, waitTimeMs: null,
            hangupCause: null, recordingName: null, transferredTo: null, transferType: null, linkedSessionId: null,
            hangupSource: null, wrapUpDurationMs: null, metadataJson: null, callIndex: null, partialCause: null);

    private static Column[] Record(
        string? agentId, string agentInterface, string linkedId, DateTimeOffset startedAt,
        string? callerIdNum, string? callerIdName, string? context, string? extension, long? talkTimeMs, long? waitTimeMs,
        short? hangupCause, string? recordingName, string? transferredTo, short? transferType, string? linkedSessionId,
        short? hangupSource, long? wrapUpDurationMs, string? metadataJson, short? callIndex, string? partialCause) =>
    [
        new("tenant_id", NpgsqlDbType.Text, TenantId),
        new("session_id", NpgsqlDbType.Text, Guid.NewGuid().ToString("N")),
        new("server_id", NpgsqlDbType.Text, ServerId),
        new("direction", NpgsqlDbType.Smallint, (short)0),
        new("caller_id_num", NpgsqlDbType.Text, callerIdNum),
        new("caller_id_name", NpgsqlDbType.Text, callerIdName),
        new("agent_id", NpgsqlDbType.Text, agentId),
        new("queue_name", NpgsqlDbType.Text, QueueName),
        new("context", NpgsqlDbType.Text, context),
        new("extension", NpgsqlDbType.Text, extension),
        new("started_at", NpgsqlDbType.TimestampTz, startedAt),
        new("connected_at", NpgsqlDbType.TimestampTz, startedAt.AddSeconds(5)),
        new("completed_at", NpgsqlDbType.TimestampTz, startedAt.AddSeconds(30)),
        new("duration_ms", NpgsqlDbType.Bigint, 30_000L),
        new("talk_time_ms", NpgsqlDbType.Bigint, talkTimeMs),
        new("wait_time_ms", NpgsqlDbType.Bigint, waitTimeMs),
        new("hold_time_ms", NpgsqlDbType.Bigint, 2_000L),
        new("hangup_cause", NpgsqlDbType.Smallint, hangupCause),
        new("final_state", NpgsqlDbType.Smallint, (short)CallSessionState.Completed),
        new("event_count", NpgsqlDbType.Smallint, (short)5),
        new("created_at", NpgsqlDbType.TimestampTz, startedAt.AddSeconds(31)),
        new("recording_name", NpgsqlDbType.Varchar, recordingName),
        new("transferred_to", NpgsqlDbType.Varchar, transferredTo),
        new("transfer_type", NpgsqlDbType.Smallint, transferType),
        new("transfer_count", NpgsqlDbType.Smallint, (short)1),
        new("linked_session_id", NpgsqlDbType.Varchar, linkedSessionId),
        new("hangup_source", NpgsqlDbType.Smallint, hangupSource),
        new("wrap_up_duration_ms", NpgsqlDbType.Bigint, wrapUpDurationMs),
        new("hold_count", NpgsqlDbType.Smallint, (short)1),
        new("metadata", NpgsqlDbType.Jsonb, metadataJson),
        new("linked_id", NpgsqlDbType.Text, linkedId),
        new("call_index", NpgsqlDbType.Smallint, callIndex),
        new("partial", NpgsqlDbType.Boolean, false),
        new("partial_cause", NpgsqlDbType.Text, partialCause),
        new("agent_interface", NpgsqlDbType.Text, agentInterface),
    ];

    private static async Task<string> InsertRecordAsync(NpgsqlDataSource dataSource, Column[] record)
    {
        await using var command = dataSource.CreateCommand(
            $"INSERT INTO completed_sessions ({string.Join(", ", record.Select(c => c.Name))}) " +
            $"VALUES ({string.Join(", ", record.Select((_, i) => $"@p{i}"))})");
        for (var i = 0; i < record.Length; i++)
            command.Parameters.Add(new NpgsqlParameter($"p{i}", record[i].Type) { Value = record[i].Value ?? DBNull.Value });
        await command.ExecuteNonQueryAsync();
        return (string)record.Single(c => c.Name == "session_id").Value!;
    }

    /// <summary>Applies one version as the migrator does: the script and its tracking row in one transaction.</summary>
    private static async Task ApplyVersionAsync(NpgsqlDataSource dataSource, string sql, int version)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var script = new NpgsqlCommand(sql, connection, transaction))
        {
            await script.ExecuteNonQueryAsync();
        }

        await using (var tracking = new NpgsqlCommand($"INSERT INTO {TrackingTable} (version) VALUES ({version})", connection, transaction))
        {
            await tracking.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
    }

    private static async Task<string> ReadResourceAsync(string name)
    {
        await using var stream = typeof(PostgresSessionEventStore).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Embedded resource not found: {name}");
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync();
    }

    private static async Task<string> RowJsonAsync(NpgsqlDataSource dataSource, string sessionId, bool stripV006 = false)
    {
        var json = stripV006 ? "(to_jsonb(c) - 'first_wait_time_ms' - 'first_wait_known')" : "to_jsonb(c)";
        await using var command = dataSource.CreateCommand(
            $"SELECT {json}::text FROM completed_sessions c WHERE session_id = @session_id");
        command.Parameters.Add(new NpgsqlParameter("session_id", NpgsqlDbType.Text) { Value = sessionId });
        return (string)(await command.ExecuteScalarAsync())!;
    }

    private static List<string> KeysOf(string json) =>
        JsonNode.Parse(json)!.AsObject().Select(p => p.Key).Order(StringComparer.Ordinal).ToList();

    private static async Task<T> ScalarAsync<T>(NpgsqlDataSource dataSource, string sql)
    {
        await using var command = dataSource.CreateCommand(sql);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    private static async Task ExecuteAsync(NpgsqlDataSource dataSource, string sql)
    {
        await using var command = dataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>A column of <c>completed_sessions</c> as data type, nullability and default, or <c>&lt;missing&gt;</c>.</summary>
    private static async Task<string> ColumnAsync(NpgsqlDataSource dataSource, string column)
    {
        await using var command = dataSource.CreateCommand("""
            SELECT data_type || ':' || is_nullable || ':' || COALESCE(column_default, '')
            FROM information_schema.columns
            WHERE table_schema = 'public' AND table_name = 'completed_sessions' AND column_name = @column
            """);
        command.Parameters.Add(new NpgsqlParameter("column", NpgsqlDbType.Text) { Value = column });
        return (string?)await command.ExecuteScalarAsync() ?? "<missing>";
    }

    private static async Task<IReadOnlyList<string>> CdrSessionIdsAsync(HttpClient client, string agentId)
    {
        using var response = await client.GetAsync($"/api/v1/analytics/cdr?agent={agentId}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var list = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        return list["data"]!.AsArray().Select(r => r!["sessionId"]!.GetValue<string>()).ToList();
    }

    /// <summary>
    /// Makes the replica the event store's writer, as <see cref="CallRecordUpgradeKeepsOldRowsTests"/> does; building the
    /// host here is what runs the event store's migrator over the database.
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

    private string ConnectionString(string role) =>
        $"Host={_postgres!.Hostname};Port={_postgres.GetMappedPublicPort(5432)};" +
        $"Database=postgres;Username=postgres;Password=postgres;Application Name=eventstore-v006-upgrade-{role}";
}
