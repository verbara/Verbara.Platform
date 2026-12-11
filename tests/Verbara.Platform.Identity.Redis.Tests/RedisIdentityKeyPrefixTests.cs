using Microsoft.Extensions.Configuration;

namespace Verbara.Platform.Identity.Redis.Tests;

/// <summary>
/// The one prefix resolver both hosts call (evaluation-stacks-share-the-identity-keyring, design D1): a non-blank
/// configured value as given, anything else the default.
/// </summary>
public sealed class RedisIdentityKeyPrefixTests
{
    [Fact]
    public void Resolve_ShouldReturnTheDefault_WhenThePrefixIsUnset()
    {
        RedisIdentityKeyPrefix.Resolve(Configuration(null)).Should().Be("asterisk:identity:");
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("\t  \n")]
    public void Resolve_ShouldReturnTheDefault_WhenThePrefixIsBlank(string blank)
    {
        RedisIdentityKeyPrefix.Resolve(Configuration(blank)).Should().Be("asterisk:identity:");
    }

    [Theory]
    [InlineData("tenant-lab:identity:")]
    [InlineData("verbara:platform:identity:")]
    [InlineData(" padded:")]
    public void Resolve_ShouldReturnTheConfiguredValueAsGiven_WhenItIsNotBlank(string configured)
    {
        RedisIdentityKeyPrefix.Resolve(Configuration(configured)).Should().Be(configured);
    }

    [Fact]
    public void Default_ShouldBeTheOptionsDefault_WhenNothingOverridesIt()
    {
        RedisIdentityOptions.DefaultKeyPrefix.Should().Be("asterisk:identity:");
        new RedisIdentityOptions().KeyPrefix.Should().Be(RedisIdentityOptions.DefaultKeyPrefix);
        RedisIdentityKeyPrefix.ConfigurationKey.Should().Be("Identity:Redis:KeyPrefix");
    }

    [Fact]
    public void Resolve_ShouldThrow_WhenConfigurationIsNull()
    {
        var act = () => RedisIdentityKeyPrefix.Resolve(null!);

        act.Should().Throw<ArgumentNullException>();
    }

    private static IConfiguration Configuration(string? prefix)
    {
        var values = new Dictionary<string, string?>();
        if (prefix is not null)
            values["Identity:Redis:KeyPrefix"] = prefix;
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }
}
