using Verbara.Platform.Core;
using Microsoft.Extensions.Logging;

namespace Verbara.Platform.Identity.OidcTokenExchange;

public sealed partial class OidcUserProvisioningService : IOidcUserProvisioningService
{
    private readonly IUserStore _userStore;
    private readonly ITenantRoleStore _tenantRoles;
    private readonly IRoleTemplateStore _roleTemplates;
    private readonly IUserRoleStore _userRoles;
    private readonly ILogger<OidcUserProvisioningService> _logger;

    public OidcUserProvisioningService(
        IUserStore userStore,
        ITenantRoleStore tenantRoles,
        IRoleTemplateStore roleTemplates,
        IUserRoleStore userRoles,
        ILogger<OidcUserProvisioningService> logger)
    {
        _userStore = userStore;
        _tenantRoles = tenantRoles;
        _roleTemplates = roleTemplates;
        _userRoles = userRoles;
        _logger = logger;
    }

    public async Task<OidcProvisioningResult> ProvisionOrUpdateAsync(
        string tenantId, OidcClaimsResult claims,
        TenantAuthConfig config, CancellationToken ct)
    {
        var tid = new TenantId(tenantId);

        // 1. Look up by OIDC subject (primary identifier from IdP)
        var user = await _userStore.FindByOidcSubjectAsync(tid, claims.Subject, ct);

        if (user is not null)
        {
            // Only the profile fields the IdP vouches for, only when they differ, and only on the
            // existing row: this sign-in neither recreates a user deleted since the lookup nor writes
            // back anything else it read. The flag speaks of the stored address, so a verified claim about
            // another address does not raise it.
            var change = new UserProfileChange
            {
                DisplayName = claims.Name is not null && !string.Equals(user.DisplayName, claims.Name, StringComparison.Ordinal)
                    ? claims.Name
                    : null,
                EmailVerified = !user.EmailVerified
                    && claims.EmailVerified == OidcEmailVerification.Verified
                    && HasAddress(claims)
                    && IsSameAddress(user.Email, claims.Email)
                        ? true
                        : null,
            };

            var now = DateTimeOffset.UtcNow;
            if (change.DisplayName is not null || change.EmailVerified is not null)
            {
                if (!await _userStore.UpdateProfileAsync(tid, user.UserId, change, now, ct))
                    return OidcProvisioningResult.NoUser; // deleted since the lookup
                user.DisplayName = change.DisplayName ?? user.DisplayName;
                user.EmailVerified = change.EmailVerified ?? user.EmailVerified;
                user.UpdatedAt = now;
            }

            if (!await _userStore.SetLastLoginAtAsync(tid, user.UserId, now, ct))
                return OidcProvisioningResult.NoUser;
            user.LastLoginAt = now;

            LogOidcUserMatched(_logger, claims.Subject, user.UserId.Value, tenantId);

            return OidcProvisioningResult.SignedIn(user);
        }

        // 2. Fallback: look up by email (for users created before OIDC linking). An address the claim does not
        // vouch for links nothing, and with creation off the answer is the same whether or not an account has it.
        user = await _userStore.GetByEmailAsync(tid, claims.Email, ct);

        if ((user is not null || !config.OidcAutoCreateUsers) && LinkRefusal(claims, config) is { } refusal)
            return OidcProvisioningResult.Refused(refusal);

        if (user is not null)
        {
            // Checked on the account found, whatever the look-up treats as equal.
            if (!IsSameAddress(user.Email, claims.Email))
                return OidcProvisioningResult.Refused(OidcLinkRefusal.EmailAddressDiffers);

            var verified = claims.EmailVerified == OidcEmailVerification.Verified;
            var link = new OidcAccountLink(
                verified ? OidcEmailBasis.Verified : OidcEmailBasis.Trusted,
                ReplacedSubject: user.OidcSubject is not null
                    && !string.Equals(user.OidcSubject, claims.Subject, StringComparison.Ordinal));

            var now = DateTimeOffset.UtcNow;
            var change = new UserProfileChange
            {
                OidcSubject = claims.Subject,
                AuthProvider = "oidc",
                EmailVerified = verified ? true : null,
            };
            if (!await _userStore.UpdateProfileAsync(tid, user.UserId, change, now, ct)
                || !await _userStore.SetLastLoginAtAsync(tid, user.UserId, now, ct))
                return OidcProvisioningResult.NoUser; // deleted since the lookup

            user.OidcSubject = claims.Subject;
            user.AuthProvider = "oidc";
            user.EmailVerified = user.EmailVerified || verified;
            user.LastLoginAt = now;
            user.UpdatedAt = now;

            LogOidcUserLinked(_logger, claims.Subject, user.UserId.Value, tenantId);

            return OidcProvisioningResult.Linked(user, link);
        }

        // 3. Auto-create new user if enabled
        if (!config.OidcAutoCreateUsers)
        {
            LogOidcAutoCreateDisabled(_logger, claims.Subject, claims.Email, tenantId);
            return OidcProvisioningResult.NoUser;
        }

        var role = Enum.TryParse<UserRole>(config.OidcDefaultRole, ignoreCase: true, out var parsed)
            ? parsed
            : UserRole.Agent;

        var newUser = new User
        {
            UserId = EntityId.New(),
            TenantId = tid,
            Email = claims.Email,
            DisplayName = claims.Name ?? claims.Email,
            Role = role,
            Status = UserStatus.Active,
            CreatedAt = DateTimeOffset.UtcNow,
            AuthProvider = "oidc",
            OidcSubject = claims.Subject,
            EmailVerified = claims.EmailVerified == OidcEmailVerification.Verified && HasAddress(claims),
            LastLoginAt = DateTimeOffset.UtcNow,
        };

        await _userStore.CreateAsync(newUser, ct);

        LogOidcUserCreated(_logger, newUser.UserId.Value, claims.Email, role, tenantId);

        await GrantDefaultRoleAsync(newUser, ct);

        return OidcProvisioningResult.SignedIn(newUser);
    }

    // What the token alone decides, in the order of the reasons. The setting stands in for a claim the provider does not
    // send; a claim that is there and not true is an answer.
    private static OidcLinkRefusal? LinkRefusal(OidcClaimsResult claims, TenantAuthConfig config) => claims.EmailVerified switch
    {
        OidcEmailVerification.Missing when !config.OidcTrustEmailWithoutVerifiedClaim => OidcLinkRefusal.EmailClaimMissing,
        OidcEmailVerification.Missing or OidcEmailVerification.Verified =>
            HasAddress(claims) ? null : OidcLinkRefusal.EmailAddressDiffers,
        _ => OidcLinkRefusal.EmailNotVerified,
    };

    // A blank address names nobody, and one that is not one text value is not an address: neither is an account's own,
    // not even that of an account stored with the same text.
    private static bool HasAddress(OidcClaimsResult claims) =>
        claims.EmailIsOneText && !string.IsNullOrWhiteSpace(claims.Email);

    // Only the letters A to Z compare without case. OrdinalIgnoreCase and lower-casing also equate other letters, and
    // Ascii.EqualsIgnoreCase never equates two texts with a letter outside ASCII, not even identical ones.
    private static bool IsSameAddress(string stored, string claimed)
    {
        if (stored.Length != claimed.Length)
            return false;

        for (var i = 0; i < stored.Length; i++)
        {
            var (a, b) = (stored[i], claimed[i]);
            if (a != b && !(char.IsAsciiLetter(a) && (a ^ b) == 0x20))
                return false;
        }

        return true;
    }

    // The new user's server-side permissions come from its RBAC role, which would otherwise be attached
    // only by the role migration at the next start. Best-effort: the user exists either way, and that
    // migration grants what this could not.
    private async Task GrantDefaultRoleAsync(User user, CancellationToken ct)
    {
        try
        {
            var roleId = await DefaultTenantRole.GrantAsync(
                _tenantRoles, _roleTemplates, _userRoles, user.TenantId, user.UserId, user.Role, ct);
            if (roleId is null)
                LogDefaultRoleUnavailable(_logger, user.UserId.Value, user.TenantId.Value, user.Role);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogDefaultRoleGrantFailed(_logger, ex, user.UserId.Value, user.TenantId.Value, user.Role);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "OIDC user {Subject} matched existing user {UserId} in tenant {TenantId}")]
    private static partial void LogOidcUserMatched(ILogger logger, string subject, string userId, string tenantId);

    [LoggerMessage(Level = LogLevel.Information, Message = "OIDC user {Subject} linked to existing user {UserId} by email in tenant {TenantId}")]
    private static partial void LogOidcUserLinked(ILogger logger, string subject, string userId, string tenantId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "OIDC user {Subject} ({Email}) not found and auto-create is disabled for tenant {TenantId}")]
    private static partial void LogOidcAutoCreateDisabled(ILogger logger, string subject, string email, string tenantId);

    [LoggerMessage(Level = LogLevel.Information, Message = "OIDC auto-created user {UserId} ({Email}) with role {Role} in tenant {TenantId}")]
    private static partial void LogOidcUserCreated(ILogger logger, string userId, string email, UserRole role, string tenantId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "OIDC auto-created user {UserId} in tenant {TenantId} holds no RBAC role yet: the tenant has no role for {Role} and its role template is unknown. The role migration at the next start grants it.")]
    private static partial void LogDefaultRoleUnavailable(ILogger logger, string userId, string tenantId, UserRole role);

    [LoggerMessage(Level = LogLevel.Warning, Message = "OIDC auto-created user {UserId} in tenant {TenantId} could not be granted the RBAC role for {Role}; the role migration at the next start grants it.")]
    private static partial void LogDefaultRoleGrantFailed(ILogger logger, Exception exception, string userId, string tenantId, UserRole role);
}
