using Microsoft.Extensions.Configuration;

namespace Verbara.Platform.Identity.Redis;

/// <summary>
/// The identity key prefix a host uses for every identity store it keeps in Redis: the signing-key pool, the jti
/// revocation store, the MFA and password-reset caches, and the Api's agent presence. The Api and Realtime both resolve
/// it here, so they read and write one keyring unless a deployment configures a prefix, and then they treat it alike.
/// </summary>
public static class RedisIdentityKeyPrefix
{
    /// <summary>The configuration key both hosts read (<c>Identity__Redis__KeyPrefix</c> in the environment).</summary>
    public const string ConfigurationKey = "Identity:Redis:KeyPrefix";

    /// <summary>
    /// The configured prefix when it is non-blank, used as given; otherwise
    /// <see cref="RedisIdentityOptions.DefaultKeyPrefix"/>. An empty or whitespace-only value counts as unset.
    /// </summary>
    public static string Resolve(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var configured = configuration[ConfigurationKey];
        return string.IsNullOrWhiteSpace(configured) ? RedisIdentityOptions.DefaultKeyPrefix : configured;
    }
}
