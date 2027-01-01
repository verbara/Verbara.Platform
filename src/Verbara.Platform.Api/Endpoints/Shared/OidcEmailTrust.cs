using Verbara.Platform.Api.Services;
using Verbara.Platform.Audit;
using Verbara.Platform.Core;
using Verbara.Platform.Identity;

namespace Verbara.Platform.Api.Endpoints.Shared;

/// <summary>
/// The rules of <see cref="TenantAuthConfig.OidcTrustEmailWithoutVerifiedClaim"/> for every route that changes a
/// tenant's OIDC settings (Platform/ADR-0056): the setting belongs to the configured provider, and each change of its
/// stored value is audited.
/// </summary>
internal static partial class OidcEmailTrust
{
    /// <summary>
    /// Applies the provider address and the setting of one request; <see langword="null"/> leaves a value as it is.
    /// When the setting is on and the request changes the address, the setting goes off even if the request carries
    /// <see langword="true"/>: a client may send back the whole object it read, so that value is not a decision about
    /// the new provider. When the setting is off, one request may set the address and turn it on.
    /// </summary>
    public static void Apply(TenantAuthConfig config, string? authority, bool? trust)
    {
        var anotherProvider = authority is not null && !IsSameProvider(config.OidcAuthority, authority);
        if (authority is not null)
            config.OidcAuthority = authority;

        if (config.OidcTrustEmailWithoutVerifiedClaim && anotherProvider)
            config.OidcTrustEmailWithoutVerifiedClaim = false;
        else if (trust is { } value)
            config.OidcTrustEmailWithoutVerifiedClaim = value;
    }

    /// <summary>
    /// Records the change of the setting between <paramref name="wasTrusted"/>, the value as read, and
    /// <paramref name="saved"/>, the row just saved; records nothing when it did not change. The settings are already
    /// stored, so a failed audit write is logged and does not fail the request, and the write does not depend on the
    /// caller still being connected.
    /// </summary>
    public static async Task RecordChangeAsync(
        bool wasTrusted, TenantAuthConfig saved, ContactActor actor, IServiceProvider services)
    {
        var isTrusted = saved.OidcTrustEmailWithoutVerifiedClaim;
        if (isTrusted == wasTrusted)
            return;

        var metadata = new Dictionary<string, string>(actor.Impersonation, StringComparer.Ordinal)
        {
            ["oidc_authority"] = saved.OidcAuthority ?? string.Empty,
        };
        try
        {
            await services.GetRequiredService<IAuditService>().RecordAsync(
                tenantId: new TenantId(saved.TenantId),
                category: "auth",
                action: isTrusted ? "auth.oidc_email_trust.enabled" : "auth.oidc_email_trust.disabled",
                severity: isTrusted ? "warning" : "info",
                actorId: actor.ActorId,
                actorType: actor.ActorType,
                targetId: saved.TenantId,
                targetType: "Tenant",
                metadata: metadata,
                ct: CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogAuditFailed(
                services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(OidcEmailTrust).FullName!),
                ex, saved.TenantId, isTrusted, actor.ActorId);
        }
    }

    // Trailing slashes are dropped as the token exchange drops them when it builds the provider's URLs.
    private static bool IsSameProvider(string? stored, string requested) =>
        string.Equals((stored ?? string.Empty).TrimEnd('/'), requested.TrimEnd('/'), StringComparison.Ordinal);

    [LoggerMessage(EventId = 7506, Level = LogLevel.Error,
        Message = "The audit entry for oidcTrustEmailWithoutVerifiedClaim of tenant {TenantId}, changed to {Value} by {ActorId}, could not be written; the setting is stored.")]
    private static partial void LogAuditFailed(ILogger logger, Exception exception, string tenantId, bool value, string actorId);
}
