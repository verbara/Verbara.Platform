using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions.Execution;
using Microsoft.AspNetCore.Hosting;
using Npgsql;
using NpgsqlTypes;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Api.Tests.Conversations;

namespace Verbara.Platform.Api.Tests.Csat;

/// <summary>
/// csat-reaches-the-customer task 1.3 (spec csat "Per-queue CSAT configuration", scenarios "Queue CSAT config
/// round-trips" and "Sampling rate constraint enforced"): through the real host over a real PostgreSQL, a queue
/// update's <c>csat</c> lands in the three <c>queue_configs</c> columns and reads back the same, and a sampling rate
/// written outside 0..100 by SQL is refused by the CHECK constraint. queue-csat-drops-template-choice: a
/// <c>promptTemplateId</c> an older client still sends is neither stored in <c>csat_prompt_id</c> nor returned.
/// </summary>
public sealed class QueueCsatConfigLiveDbTests : IClassFixture<ConversationClockReconcileLiveDbTests.PostgresContainer>
{
    private readonly ConversationClockReconcileLiveDbTests.PostgresContainer _postgres;

    public QueueCsatConfigLiveDbTests(ConversationClockReconcileLiveDbTests.PostgresContainer postgres) => _postgres = postgres;

    [Fact]
    public async Task UpdateQueue_ShouldWriteTheThreeCsatColumnsAndNoTemplate_WhenAnOlderClientStillSendsATemplateId()
    {
        await using var env = await Env.CreateAsync(_postgres);
        var queueId = await env.CreateQueueAsync("Support");

        using var response = await env.Client.PutAsync(
            new Uri($"/api/v1/admin/queues/{queueId}", UriKind.Relative),
            JsonContent.Create(new Dictionary<string, object?>
            {
                ["csat"] = new Dictionary<string, object?>
                {
                    ["enabled"] = true, ["preferredChannel"] = "webchat", ["promptTemplateId"] = "tpl-old", ["samplingRatePercent"] = 20,
                },
            }));
        var body = await response.Content.ReadAsStringAsync();
        using var read = await env.Client.GetAsync(new Uri($"/api/v1/admin/queues/{queueId}", UriKind.Relative));
        var csat = JsonNode.Parse(await read.Content.ReadAsStringAsync())!["csat"]!;

        using var scope = new AssertionScope();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        csat["enabled"]!.GetValue<bool>().Should().BeTrue();
        csat["preferredChannel"]!.GetValue<string>().Should().Be("webchat");
        csat.AsObject().ContainsKey("promptTemplateId").Should().BeFalse();
        csat["samplingRatePercent"]!.GetValue<int>().Should().Be(20);
        (await env.RowAsync(queueId)).Should().Be("True|webchat||20");
    }

    [Fact]
    public async Task Update_ShouldBeRejectedByTheCheckConstraint_WhenSqlWritesASamplingRateOutside0To100()
    {
        await using var env = await Env.CreateAsync(_postgres);
        var queueId = await env.CreateQueueAsync("Sales");

        var act = async () => await env.SetSamplingRateAsync(queueId, 101);

        (await act.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
    }

    private sealed class Host(string connectionString) : AuthenticatedPlatformApiFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("ConnectionStrings:Postgres", connectionString);
        }
    }

    private sealed class Env : IAsyncDisposable
    {
        private readonly Host _host;
        private readonly NpgsqlDataSource _db;

        private Env(string connectionString)
        {
            _host = new Host(connectionString);
            Client = _host.CreateAuthenticatedClient();
            _db = NpgsqlDataSource.Create(connectionString);
        }

        public HttpClient Client { get; }

        public static async Task<Env> CreateAsync(ConversationClockReconcileLiveDbTests.PostgresContainer postgres)
        {
            var name = $"qcsat_{Guid.NewGuid():N}";
            await using (var admin = NpgsqlDataSource.Create(postgres.ConnectionStringFor("postgres")))
            await using (var cmd = admin.CreateCommand($"CREATE DATABASE {name}"))
                await cmd.ExecuteNonQueryAsync();
            var connectionString = postgres.ConnectionStringFor(name);
            DatabaseMigrationService.ApplyMigrations(connectionString);
            return new Env(connectionString);
        }

        public async Task<string> CreateQueueAsync(string name)
        {
            using var response = await Client.PostAsync(
                new Uri("/api/v1/admin/queues", UriKind.Relative), JsonContent.Create(new { name }));
            var body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.Created, body);
            return JsonNode.Parse(body)!["id"]!.GetValue<string>();
        }

        /// <summary>The queue's CSAT columns, the unused <c>csat_prompt_id</c> included, as <c>enabled|channel|prompt|rate</c>.</summary>
        public async Task<string> RowAsync(string queueId)
        {
            await using var cmd = _db.CreateCommand(
                "SELECT csat_enabled, csat_channel, csat_prompt_id, csat_sampling_rate FROM queue_configs WHERE queue_id = @Id");
            cmd.Parameters.Add(new NpgsqlParameter("Id", NpgsqlDbType.Text) { Value = queueId });
            await using var reader = await cmd.ExecuteReaderAsync();
            (await reader.ReadAsync()).Should().BeTrue();
            return string.Join('|',
                reader.GetBoolean(0),
                reader.IsDBNull(1) ? "" : reader.GetString(1),
                reader.IsDBNull(2) ? "" : reader.GetString(2),
                reader.IsDBNull(3) ? "" : reader.GetInt32(3).ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        public async Task SetSamplingRateAsync(string queueId, int rate)
        {
            await using var cmd = _db.CreateCommand("UPDATE queue_configs SET csat_sampling_rate = @Rate WHERE queue_id = @Id");
            cmd.Parameters.Add(new NpgsqlParameter("Rate", NpgsqlDbType.Integer) { Value = rate });
            cmd.Parameters.Add(new NpgsqlParameter("Id", NpgsqlDbType.Text) { Value = queueId });
            await cmd.ExecuteNonQueryAsync();
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _host.DisposeAsync();
            await _db.DisposeAsync();
        }
    }
}
