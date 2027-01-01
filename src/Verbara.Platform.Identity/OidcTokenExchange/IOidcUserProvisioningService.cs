namespace Verbara.Platform.Identity.OidcTokenExchange;

public interface IOidcUserProvisioningService
{
    /// <summary>
    /// Finds the user of a validated ID token by its subject, else links the account that has its e-mail address if the
    /// address may link one (Platform/ADR-0056), else creates a user if the tenant allows it. A refused link writes nothing.
    /// </summary>
    Task<OidcProvisioningResult> ProvisionOrUpdateAsync(
        string tenantId, OidcClaimsResult claims,
        TenantAuthConfig config, CancellationToken ct);
}
