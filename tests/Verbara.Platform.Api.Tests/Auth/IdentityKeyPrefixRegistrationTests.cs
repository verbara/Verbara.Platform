using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Verbara.Platform.Identity.Redis;
using Microsoft.AspNetCore.Mvc.Testing;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Queues.Services;

namespace Verbara.Platform.Api.Tests.Auth;

/// <summary>
/// The identity key prefix the Api host registers when <c>ConnectionStrings:IdentityRedis</c> is set
/// (evaluation-stacks-share-the-identity-keyring, design D1): one resolver for the signing-key pool options and the
/// agent presence store. No Redis is reached: the connection string points at a closed port with
/// <c>abortConnect=false</c>, and only the composed registrations are read. The written keys are covered against a
/// real Redis by <c>Verbara.Platform.Api.Redis.Tests</c>.
/// </summary>
public sealed class IdentityKeyPrefixRegistrationTests
{
    private const string UnreachableRedis = "127.0.0.1:1,abortConnect=false,connectTimeout=200";

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void KeyPrefix_ShouldBeTheApisDefault_WhenNoneOrABlankOneIsConfigured(string? prefix)
    {
        using var factory = FactoryWith(prefix);

        factory.Services.GetRequiredService<IOptions<RedisIdentityOptions>>().Value.KeyPrefix
            .Should().Be(RedisIdentityOptions.DefaultKeyPrefix, because: "a blank prefix counts as unset on the Api");
    }

    [Fact]
    public void KeyPrefix_ShouldBeTheConfiguredValue_WhenOneIsSet()
    {
        using var factory = FactoryWith("tenant-lab:identity:");

        factory.Services.GetRequiredService<IOptions<RedisIdentityOptions>>().Value.KeyPrefix
            .Should().Be("tenant-lab:identity:");
    }

    [Fact]
    public void PresenceStore_ShouldBeTheRedisStore_WhenIdentityRedisIsSet()
    {
        using var factory = FactoryWith(null);

        factory.Services.GetRequiredService<IAgentLivenessStore>()
            .Should().BeOfType<RedisAgentLivenessStore>(because: "the presence keys are shared across replicas");
    }

    private static WebApplicationFactory<Program> FactoryWith(string? prefix) =>
        new PlatformApiFactory().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:IdentityRedis", UnreachableRedis);
            if (prefix is not null)
                builder.UseSetting("Identity:Redis:KeyPrefix", prefix);
        });
}
