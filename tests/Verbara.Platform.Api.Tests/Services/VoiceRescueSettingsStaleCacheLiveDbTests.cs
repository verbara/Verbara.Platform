using System.Net;
using System.Net.Http.Json;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Identity;

namespace Verbara.Platform.Api.Tests.Services;

/// <summary>
/// rescue-callback-follows-the-dial-outcome task 1.3 (design D5): the stale-cache save of the two SQL-only voice-rescue
/// columns. The real Api host over a Testcontainers Postgres (migrations applied at boot, the real
/// <see cref="CachedTenantAuthConfigStore"/> with its 60 s TTL). A read caches retries 2 and grace 25; an operator then
/// sets both to 0 by SQL, which invalidates nothing; an unrelated auth-settings save (<c>PUT /admin/auth/config</c>,
/// the <c>AuthAdminEndpoints</c> path) loads the cached row and saves it whole. The columns must still hold the SQL
/// values: the whole-row save never names them.
/// </summary>
public sealed class VoiceRescueSettingsStaleCacheLiveDbTests : IAsyncLifetime
{
    private const string Tenant = AuthenticatedPlatformApiFactory.TestTenantId;

    private IContainer? _postgres;
    private string _connectionString = null!;

    public async Task InitializeAsync()
    {
        _postgres = new ContainerBuilder("postgres:18-alpine")
            .WithEnvironment("POSTGRES_PASSWORD", "postgres")
            .WithEnvironment("POSTGRES_DB", "postgres")
            .WithPortBinding(5432, true)
            // `-h 127.0.0.1` probes over TCP: the entrypoint first runs a socket-only temporary server.
            .WithWaitStrategy(Wait.ForUnixContainer()
                .UntilCommandIsCompleted("pg_isready", "-U", "postgres", "-h", "127.0.0.1"))
            .Build();
        await _postgres.StartAsync();
        _connectionString = $"Host={_postgres.Hostname};Port={_postgres.GetMappedPublicPort(5432)};" +
            "Database=postgres;Username=postgres;Password=postgres";
    }

    public async Task DisposeAsync()
    {
        if (_postgres is not null) await _postgres.DisposeAsync();
    }

    [Fact]
    public async Task UpdateAuthConfig_ShouldKeepTheSqlSetRescueValues_WhenTheCachedRowCarriesTheDefaults()
    {
        using var factory = new AuthenticatedPlatformApiFactory().WithWebHostBuilder(builder =>
            builder.UseSetting("ConnectionStrings:Postgres", _connectionString));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("Authorization", $"Bearer {AuthenticatedPlatformApiFactory.TestApiKey}");
        client.DefaultRequestHeaders.Add("X-Tenant-Id", Tenant);
        await using var db = NpgsqlDataSource.Create(_connectionString);

        // The tenant's row exists (as after any earlier settings save), then a read warms the cache with it.
        using (var create = await client.PutAsJsonAsync("/api/v1/admin/auth/config", new { lockoutThreshold = 6 }))
            create.StatusCode.Should().Be(HttpStatusCode.OK, await create.Content.ReadAsStringAsync());
        var store = factory.Services.GetRequiredService<ITenantAuthConfigStore>();
        store.Should().BeOfType<CachedTenantAuthConfigStore>();
        var cached = await store.GetAsync(Tenant, CancellationToken.None);
        cached!.VoiceCallbackMaxRetries.Should().Be(2);
        cached.VoiceCallbackGraceSeconds.Should().Be(25);

        await ExecuteAsync(db,
            "UPDATE tenant_auth_config SET voice_callback_max_retries = 0, voice_callback_grace_seconds = 0 " +
            "WHERE tenant_id = @TenantId");
        (await store.GetAsync(Tenant, CancellationToken.None))!.VoiceCallbackMaxRetries
            .Should().Be(2, "the SQL UPDATE invalidates nothing: the cache still holds the pre-UPDATE row");

        using (var save = await client.PutAsJsonAsync("/api/v1/admin/auth/config", new { lockoutThreshold = 7 }))
            save.StatusCode.Should().Be(HttpStatusCode.OK, await save.Content.ReadAsStringAsync());

        (await IntAsync(db, "voice_callback_max_retries")).Should().Be(0, "the whole-row save never writes the retries (D5)");
        (await IntAsync(db, "voice_callback_grace_seconds")).Should().Be(0, "the whole-row save never writes the grace (D5)");
        (await IntAsync(db, "lockout_threshold")).Should().Be(7, "the unrelated field changed");
        var reread = await store.GetAsync(Tenant, CancellationToken.None);
        reread!.VoiceCallbackMaxRetries.Should().Be(0);
        reread.VoiceCallbackGraceSeconds.Should().Be(0);
    }

    private static async Task ExecuteAsync(NpgsqlDataSource db, string sql)
    {
        await using var cmd = db.CreateCommand(sql);
        cmd.Parameters.Add(new NpgsqlParameter("TenantId", NpgsqlDbType.Text) { Value = Tenant });
        (await cmd.ExecuteNonQueryAsync()).Should().Be(1);
    }

    private static async Task<int> IntAsync(NpgsqlDataSource db, string column)
    {
        await using var cmd = db.CreateCommand($"SELECT {column}::int FROM tenant_auth_config WHERE tenant_id = @TenantId");
        cmd.Parameters.Add(new NpgsqlParameter("TenantId", NpgsqlDbType.Text) { Value = Tenant });
        return (int)(await cmd.ExecuteScalarAsync())!;
    }
}
