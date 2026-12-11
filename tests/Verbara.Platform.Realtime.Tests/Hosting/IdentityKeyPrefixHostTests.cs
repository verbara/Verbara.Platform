using Verbara.Platform.Identity.Redis;
using Verbara.Platform.Identity.Redis.Tests;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Verbara.Platform.Realtime.Tests.Hosting;

/// <summary>
/// The identity key prefix the shipped Realtime host composes (evaluation-stacks-share-the-identity-keyring, design D1):
/// the Api's default when none is configured or the configured value is blank, the configured value otherwise. The
/// signing-key pool and the jti revocation store both live under it, so a Realtime prefix that differs from the Api's
/// refuses every token the Api issues.
/// </summary>
/// <remarks>Needs Docker: the host's Postgres (<see cref="RealtimeHostFixture"/>) and the identity Redis.</remarks>
[Collection("Redis")]
public sealed class IdentityKeyPrefixHostTests : IClassFixture<RealtimeHostFixture>
{
    /// <summary>The Api's default, written out: a change to it must be a decision, not a side effect.</summary>
    private const string ApiDefaultPrefix = "asterisk:identity:";

    private readonly RealtimeHostFixture _host;
    private readonly RedisFixture _redis;

    public IdentityKeyPrefixHostTests(RealtimeHostFixture host, RedisFixture redis)
    {
        _host = host;
        _redis = redis;
    }

    [Fact]
    public void KeyPrefix_ShouldBeTheApisDefault_WhenIdentityRedisIsSetWithoutAPrefix()
    {
        using var realtime = HostWith(prefix: null);

        realtime.Services.GetRequiredService<IOptions<RedisIdentityOptions>>().Value.KeyPrefix
            .Should().Be(ApiDefaultPrefix, because: "Realtime reads the pool and the revocations where the Api writes them by default");
        new RedisIdentityOptions().KeyPrefix.Should().Be(ApiDefaultPrefix, because: "the Api's default is this value");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void KeyPrefix_ShouldBeTheApisDefault_WhenTheConfiguredPrefixIsBlank(string blank)
    {
        using var realtime = HostWith(blank);

        realtime.Services.GetRequiredService<IOptions<RedisIdentityOptions>>().Value.KeyPrefix
            .Should().Be(ApiDefaultPrefix, because: "a blank prefix counts as unset on both hosts");
    }

    [Fact]
    public void KeyPrefix_ShouldBeTheConfiguredValue_WhenOneIsSet()
    {
        using var realtime = HostWith("tenant-lab:identity:");

        realtime.Services.GetRequiredService<IOptions<RedisIdentityOptions>>().Value.KeyPrefix
            .Should().Be("tenant-lab:identity:");
    }

    private WebApplicationFactory<Program> HostWith(string? prefix) =>
        _host.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:IdentityRedis", _redis.ConnectionString);
            if (prefix is not null)
                builder.UseSetting("Identity:Redis:KeyPrefix", prefix);
        });
}
