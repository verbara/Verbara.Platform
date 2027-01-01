namespace Verbara.Platform.Identity.OidcTokenExchange;

/// <summary>
/// What a validated sign-in led to: a user, a refused link, or neither. "Neither" means that the user was deleted since
/// it was read, or that no account has the address and the tenant does not create users.
/// </summary>
public sealed record OidcProvisioningResult
{
    private OidcProvisioningResult()
    {
    }

    /// <summary>The user the sign-in goes on with; <see langword="null"/> when there is none.</summary>
    public User? User { get; private init; }

    /// <summary>The link this sign-in made between an existing account and the token's subject, if it made one.</summary>
    public OidcAccountLink? Link { get; private init; }

    /// <summary>Why the token's address may not link an account; set only when that is why there is no user.</summary>
    public OidcLinkRefusal? Refusal { get; private init; }

    /// <summary>No user and no refused link.</summary>
    public static OidcProvisioningResult NoUser { get; } = new();

    /// <summary>The account already linked to the subject, or a user this sign-in created.</summary>
    public static OidcProvisioningResult SignedIn(User user) => new() { User = user };

    /// <summary>An existing account that this sign-in linked to the subject.</summary>
    public static OidcProvisioningResult Linked(User user, OidcAccountLink link) => new() { User = user, Link = link };

    /// <summary>A refused link; nothing was written.</summary>
    public static OidcProvisioningResult Refused(OidcLinkRefusal refusal) => new() { Refusal = refusal };
}

/// <summary>A link made by a sign-in.</summary>
/// <param name="Basis">Why the token's address was accepted.</param>
/// <param name="ReplacedSubject">Whether the account was linked to another subject before.</param>
public sealed record OidcAccountLink(OidcEmailBasis Basis, bool ReplacedSubject);

/// <summary>Why a token's address was accepted to link an account.</summary>
public enum OidcEmailBasis
{
    /// <summary>The provider said that the address is verified.</summary>
    Verified,

    /// <summary>
    /// The provider sent no <c>email_verified</c>, and the tenant trusts it without the claim
    /// (<see cref="TenantAuthConfig.OidcTrustEmailWithoutVerifiedClaim"/>).
    /// </summary>
    Trusted,
}

/// <summary>Why a token's address may not link an account; the first that applies, in this order.</summary>
public enum OidcLinkRefusal
{
    /// <summary>The provider sent no <c>email_verified</c>, and the tenant does not trust it without the claim.</summary>
    EmailClaimMissing,

    /// <summary>The provider sent the claim and it is not true; no setting excuses this.</summary>
    EmailNotVerified,

    /// <summary>
    /// The address is not the account's own: it found an account with another one, or it is blank or not one text value,
    /// which no account's address equals.
    /// </summary>
    EmailAddressDiffers,
}
