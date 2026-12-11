using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Verbara.Platform.Api.Tests;
using Verbara.Platform.Core;
using Verbara.Platform.Identity.Redis;
using Verbara.Platform.Identity.Redis.Tests;
using Verbara.Platform.Queues.Services;

namespace Verbara.Platform.Api.Redis.Tests;

/// <summary>
/// The identity key prefix the shipped Api host composes (evaluation-stacks-share-the-identity-keyring, design D1), for
/// every identity store it keeps in Redis: the registered <see cref="RedisIdentityOptions"/> (signing-key pool,
/// revocation, MFA and reset caches) and the agent presence store, whose prefix is private, so the key it writes in
/// Redis is the observation.
/// </summary>
[Collection("Redis")]
public sealed class IdentityKeyPrefixApiHostTests
{
    /// <summary>The Api's default, written out: a change to it must be a decision, not a side effect.</summary>
    private const string ApiDefaultPrefix = "asterisk:identity:";

    private readonly RedisFixture _redis;

    public IdentityKeyPrefixApiHostTests(RedisFixture redis) => _redis = redis;

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task IdentityStores_ShouldUseTheDefaultPrefix_WhenNoneOrABlankOneIsConfigured(string? prefix)
    {
        var (host, api) = HostWith(prefix);
        using var _ = host;

        api.GetRequiredService<IOptions<RedisIdentityOptions>>().Value.KeyPrefix.Should().Be(ApiDefaultPrefix);
        (await WritePresenceAsync(api)).Should().StartWith(ApiDefaultPrefix,
            because: "a blank prefix counts as unset for the presence store too");
    }

    [Fact]
    public async Task IdentityStores_ShouldUseTheConfiguredPrefix_WhenOneIsSet()
    {
        var (host, api) = HostWith("tenant-lab:identity:");
        using var _ = host;

        api.GetRequiredService<IOptions<RedisIdentityOptions>>().Value.KeyPrefix.Should().Be("tenant-lab:identity:");
        (await WritePresenceAsync(api)).Should().StartWith("tenant-lab:identity:");
    }

    /// <summary>The real Api host on the shared identity Redis; <c>Program</c> is named by neither side (Mail has one too).</summary>
    private (IDisposable Host, IServiceProvider Services) HostWith(string? prefix)
    {
        var host = new PlatformApiFactory().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:IdentityRedis", _redis.ConnectionString);
            if (prefix is not null)
                builder.UseSetting("Identity:Redis:KeyPrefix", prefix);
        });
        return (host, host.Services);
    }

    /// <summary>Writes one agent's presence through the host's store and returns the one Redis key it wrote.</summary>
    private async Task<string> WritePresenceAsync(IServiceProvider api)
    {
        var agentId = EntityId.New();
        using (var scope = api.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IAgentLivenessStore>().TouchAsync(
                new TenantId("prefix-test"), agentId, TimeSpan.FromMinutes(1), "prefix-test-node", CancellationToken.None);
        }

        var server = _redis.Redis.GetServer(_redis.Redis.GetEndPoints()[0]);
        var keys = new List<string>();
        await foreach (var key in server.KeysAsync(pattern: $"*presence:agent:prefix-test:{agentId.Value}"))
            keys.Add(key.ToString());
        return keys.Should().ContainSingle(because: "the presence store writes the agent's key in the shared Redis").Subject;
    }
}
