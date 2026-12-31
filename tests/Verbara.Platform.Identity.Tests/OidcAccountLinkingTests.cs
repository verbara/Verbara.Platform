using System.Security.Cryptography;
using System.Text.Json;
using Verbara.Platform.Core;
using Verbara.Platform.Identity.OidcTokenExchange;
using Verbara.Platform.Storage.InMemory;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.Tokens;
using NSubstitute;

namespace Verbara.Platform.Identity.Tests;

/// <summary>
/// How the email_verified claim of an ID token is read, and when a sign-in links the account that holds the
/// token's address.
/// </summary>
public sealed class OidcAccountLinkingTests
{
    private const string Authority = "https://idp.example.com";
    private const string ClientId = "client-id";
    private const string Nonce = "nonce-1";
    private const string Tenant = "tenant-1";
    private const string Address = "person@example.com";
    private const string EmailUri = "\"http://schemas.xmlsoap.org/ws/2005/05/identity/claims/emailaddress\":\"other@example.com\"";

    private readonly InMemoryUserStore _users = new();

    // --- Reading the claim ---

    [Theory]
    [InlineData("true", OidcEmailVerification.Verified)]
    [InlineData("\"true\"", OidcEmailVerification.Verified)]
    [InlineData("\"True\"", OidcEmailVerification.Verified)]
    [InlineData("false", OidcEmailVerification.NotVerified)]
    [InlineData("\"false\"", OidcEmailVerification.NotVerified)]
    [InlineData("null", OidcEmailVerification.NotVerified)]
    [InlineData("1", OidcEmailVerification.NotVerified)]
    [InlineData("\"1\"", OidcEmailVerification.NotVerified)]
    [InlineData("\"\"", OidcEmailVerification.NotVerified)]
    [InlineData("\" true\"", OidcEmailVerification.NotVerified)]
    [InlineData("[]", OidcEmailVerification.NotVerified)]
    [InlineData("[true]", OidcEmailVerification.NotVerified)]
    [InlineData("[\"true\"]", OidcEmailVerification.NotVerified)]
    [InlineData("[true,false]", OidcEmailVerification.NotVerified)]
    [InlineData("[false,true]", OidcEmailVerification.NotVerified)]
    [InlineData("{\"value\":true}", OidcEmailVerification.NotVerified)]
    [InlineData(null, OidcEmailVerification.Missing)]
    public async Task ValidateIdTokenAsync_ShouldReadEmailVerified_WhenTheClaimHasThisForm(string? json, OidcEmailVerification expected)
    {
        var claims = await ValidateAsync(json, tokenIssuer: Authority, discoveryIssuer: Authority);

        claims.EmailVerified.Should().Be(expected);
    }

    [Fact]
    public void OidcEmailVerification_ShouldBeNotVerified_WhenNobodyAssignsIt() =>
        default(OidcEmailVerification).Should().Be(OidcEmailVerification.NotVerified);

    [Fact]
    public async Task ValidateIdTokenAsync_ShouldThrow_WhenTheTokenIssuerIsNotTheDiscoveryIssuer()
    {
        var act = () => ValidateAsync("true", tokenIssuer: "https://other.example.com", discoveryIssuer: Authority);

        await act.Should().ThrowAsync<SecurityTokenInvalidIssuerException>();
    }

    // --- Reading the address and the subject ---

    /// <summary>
    /// The address is the token's <c>email</c> member, and <c>email_verified</c> speaks of that member alone. An address
    /// that the token carries in another form is read, because a linked account signs in with any address, and is never
    /// verified, nor counted as one whose claim is missing.
    /// </summary>
    [Theory]
    [InlineData("\"email\":\"me@example.com\",\"email_verified\":true", "me@example.com", OidcEmailVerification.Verified)]
    [InlineData(EmailUri + ",\"email\":\"me@example.com\",\"email_verified\":true", "me@example.com", OidcEmailVerification.Verified)]
    [InlineData("\"email\":\"me@example.com\",\"email_verified\":true," + EmailUri, "me@example.com", OidcEmailVerification.Verified)]
    [InlineData(EmailUri + ",\"email\":\"me@example.com\"", "me@example.com", OidcEmailVerification.Missing)]
    [InlineData(EmailUri + ",\"email_verified\":true", "other@example.com", OidcEmailVerification.NotVerified)]
    [InlineData(EmailUri, "other@example.com", OidcEmailVerification.NotVerified)]
    [InlineData("\"email\":[\"other@example.com\",\"me@example.com\"],\"email_verified\":true", "other@example.com", OidcEmailVerification.NotVerified)]
    [InlineData("\"email\":[\"me@example.com\"],\"email_verified\":true", "me@example.com", OidcEmailVerification.NotVerified)]
    [InlineData("\"email\":[\"other@example.com\",\"me@example.com\"]", "other@example.com", OidcEmailVerification.NotVerified)]
    public async Task ValidateIdTokenAsync_ShouldReadTheAddressAndItsVerification_WhenTheTokenCarriesTheseMembers(
        string members, string expectedAddress, OidcEmailVerification expected)
    {
        var claims = await ValidateMembersAsync("\"sub\":\"subject-1\"," + members);

        (claims.Email, claims.EmailVerified).Should().Be((expectedAddress, expected));
    }

    [Fact]
    public async Task ValidateIdTokenAsync_ShouldThrow_WhenTheTokenHasNoAddress()
    {
        var act = () => ValidateMembersAsync("\"sub\":\"subject-1\",\"email_verified\":true");

        await act.Should().ThrowAsync<SecurityTokenValidationException>().WithMessage("*email*");
    }

    [Theory]
    [InlineData("\"sub\":\"subject-1\"", "subject-1")]
    [InlineData("\"nameid\":\"other\",\"sub\":\"subject-1\"", "subject-1")]
    [InlineData("\"sub\":\"subject-1\",\"nameid\":\"other\"", "subject-1")]
    [InlineData("\"http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier\":\"other\",\"sub\":\"subject-1\"", "subject-1")]
    [InlineData("\"sub\":\"2026-12-31T00:00:00Z\"", "2026-12-31T00:00:00Z")]
    [InlineData("\"sub\":1234567", "1234567")]
    [InlineData("\"sub\":12345678901", "12345678901")]
    public async Task ValidateIdTokenAsync_ShouldReadTheSubMember_WhenTheTokenHasOne(string members, string expected)
    {
        var claims = await ValidateMembersAsync(members + ",\"email\":\"me@example.com\"");

        claims.Subject.Should().Be(expected);
    }

    [Theory]
    [InlineData("\"nameid\":\"other\"")]
    [InlineData("\"nameid\":\"other\",\"sub\":null")]
    [InlineData("\"sub\":\"\"")]
    public async Task ValidateIdTokenAsync_ShouldThrow_WhenTheTokenHasNoSubject(string members)
    {
        var act = () => ValidateMembersAsync(members + ",\"email\":\"me@example.com\"");

        await act.Should().ThrowAsync<SecurityTokenValidationException>().WithMessage("*sub*");
    }

    /// <summary>The token library refuses these payloads before any claim is read.</summary>
    [Theory]
    [InlineData("\"sub\":[\"other\",\"subject-1\"]")]
    [InlineData("\"sub\":[\"subject-1\"]")]
    [InlineData("\"sub\":{\"id\":\"subject-1\"}")]
    public async Task ValidateIdTokenAsync_ShouldThrow_WhenTheSubjectIsNotOneValue(string members)
    {
        var act = () => ValidateMembersAsync(members + ",\"email\":\"me@example.com\"");

        await act.Should().ThrowAsync<ArgumentException>();
    }

    // --- Linking: what the token says about the address, and the tenant's setting ---

    /// <summary>
    /// Each state that may not link, with its reason, for both roles, with creation of users on and off, and for an
    /// account with no linked subject or with another one.
    /// </summary>
    public static TheoryData<OidcEmailVerification, bool, OidcLinkRefusal, UserRole, bool, string?> RefusedStates()
    {
        var data = new TheoryData<OidcEmailVerification, bool, OidcLinkRefusal, UserRole, bool, string?>();
        foreach (var role in new[] { UserRole.Agent, UserRole.Admin })
        foreach (var autoCreate in new[] { true, false })
        foreach (var linked in new[] { null, "subject-linked" })
        {
            data.Add(OidcEmailVerification.NotVerified, false, OidcLinkRefusal.EmailNotVerified, role, autoCreate, linked);
            data.Add(OidcEmailVerification.NotVerified, true, OidcLinkRefusal.EmailNotVerified, role, autoCreate, linked);
            data.Add(OidcEmailVerification.Missing, false, OidcLinkRefusal.EmailClaimMissing, role, autoCreate, linked);
        }

        return data;
    }

    /// <summary>Every state of the claim, with the tenant's setting and its creation of users on and off.</summary>
    public static TheoryData<OidcEmailVerification, bool, bool> EveryState()
    {
        var data = new TheoryData<OidcEmailVerification, bool, bool>();
        foreach (var state in Enum.GetValues<OidcEmailVerification>())
        foreach (var trust in new[] { false, true })
        foreach (var autoCreate in new[] { true, false })
            data.Add(state, trust, autoCreate);
        return data;
    }

    [Theory]
    [MemberData(nameof(RefusedStates))]
    public async Task ProvisionOrUpdateAsync_ShouldRefuseAndLeaveTheAccountAsItWas_WhenTheAddressIsNotVerified(
        OidcEmailVerification state, bool trust, OidcLinkRefusal reason, UserRole role, bool autoCreate, string? linked)
    {
        var account = await AddAsync(role, linked);

        var result = await ProvisionAsync(new OidcClaimsResult("subject-1", Address, "Another Name", state), autoCreate, trust);

        (await StoredAsync(account)).Should().BeEquivalentTo(account, because: "a refused link writes nothing");
        result.Should().Be(OidcProvisioningResult.Refused(reason));
        (await CountAsync()).Should().Be(1);
    }

    [Theory]
    [InlineData(OidcEmailVerification.Verified, false, OidcEmailBasis.Verified, null, true)]
    [InlineData(OidcEmailVerification.Verified, true, OidcEmailBasis.Verified, null, false)]
    [InlineData(OidcEmailVerification.Missing, true, OidcEmailBasis.Trusted, null, true)]
    [InlineData(OidcEmailVerification.Missing, true, OidcEmailBasis.Trusted, null, false)]
    [InlineData(OidcEmailVerification.Verified, false, OidcEmailBasis.Verified, "subject-linked", true)]
    [InlineData(OidcEmailVerification.Verified, true, OidcEmailBasis.Verified, "subject-linked", false)]
    [InlineData(OidcEmailVerification.Missing, true, OidcEmailBasis.Trusted, "subject-linked", true)]
    public async Task ProvisionOrUpdateAsync_ShouldLinkTheAccount_WhenTheAddressIsVerifiedOrTheProviderIsTrustedWithoutTheClaim(
        OidcEmailVerification state, bool trust, OidcEmailBasis basis, string? linked, bool autoCreate)
    {
        var account = await AddAsync(UserRole.Admin, linked);

        var result = await ProvisionAsync(new OidcClaimsResult("subject-1", Address, null, state), autoCreate, trust);

        result.User!.UserId.Should().Be(account.UserId);
        result.Link.Should().Be(new OidcAccountLink(basis, ReplacedSubject: linked is not null));
        result.Refusal.Should().BeNull();
        var stored = await StoredAsync(account);
        (stored.OidcSubject, stored.AuthProvider).Should().Be(("subject-1", "oidc"));
        stored.EmailVerified.Should().Be(state == OidcEmailVerification.Verified, because: "the setting never raises the flag");
        result.User.EmailVerified.Should().Be(stored.EmailVerified);
    }

    [Fact]
    public async Task ProvisionOrUpdateAsync_ShouldKeepTheFlag_WhenAnAccountAlreadyVerifiedIsLinkedByTrust()
    {
        var account = await AddAsync(UserRole.Admin, subject: null, emailVerified: true);

        var result = await ProvisionAsync(new OidcClaimsResult("subject-1", Address, null, OidcEmailVerification.Missing), trust: true);

        result.User!.EmailVerified.Should().BeTrue();
        (await StoredAsync(account)).EmailVerified.Should().BeTrue();
    }

    // --- Linking: the claimed address is the account's own ---

    [Theory]
    [InlineData("Kate@example.com", "kate@EXAMPLE.com")]
    [InlineData("jos\u00E9@example.com", "JOS\u00E9@example.com")]
    public async Task ProvisionOrUpdateAsync_ShouldLinkTheAccount_WhenOnlyTheCaseOfLettersAToZDiffers(string stored, string claimed)
    {
        var account = await AddAsync(UserRole.Admin, subject: null, email: stored);

        var result = await ProvisionAsync(new OidcClaimsResult("subject-1", claimed, null, OidcEmailVerification.Verified));

        result.User!.UserId.Should().Be(account.UserId);
        var after = await StoredAsync(account);
        (after.OidcSubject, after.Email, after.EmailVerified).Should().Be(("subject-1", stored, true));
    }

    /// <summary>
    /// The look-up is replaced by one that returns the account for any address, because the rule holds whatever a look-up
    /// treats as equal. U+212A (KELVIN SIGN) lower-cases to an ASCII k, U+0130 to an i in some collations; the pairs
    /// "@" and "`", "[" and "{" differ in the bit that tells A from a, and are not letters.
    /// </summary>
    [Theory]
    [InlineData("JOS\u00C9@example.com", "jos\u00E9@example.com", OidcEmailVerification.Verified, false)]
    [InlineData("kate@example.com", "\u212Aate@example.com", OidcEmailVerification.Verified, false)]
    [InlineData("kate@example.com", "\u212Aate@example.com", OidcEmailVerification.Missing, true)]
    [InlineData("kim@example.com", "k\u0130m@example.com", OidcEmailVerification.Verified, false)]
    [InlineData("kate@example.com", "kate`example.com", OidcEmailVerification.Verified, false)]
    [InlineData("k[ate@example.com", "k{ate@example.com", OidcEmailVerification.Verified, false)]
    [InlineData("kate@example.com", "kate@example.com ", OidcEmailVerification.Verified, false)]
    [InlineData("kate@example.com", "kate@example.co", OidcEmailVerification.Verified, false)]
    public async Task ProvisionOrUpdateAsync_ShouldRefuseTheLink_WhenTheLookUpReturnsAnAccountWithAnotherAddress(
        string stored, string claimed, OidcEmailVerification state, bool trust)
    {
        var lookUp = LookUpReturning(Account(UserRole.Admin, subject: null, email: stored));

        var result = await ProvisionAsync(new OidcClaimsResult("subject-1", claimed, null, state), trust: trust, users: lookUp);

        await ShouldHaveWrittenNothingAsync(lookUp);
        result.Should().Be(OidcProvisioningResult.Refused(OidcLinkRefusal.EmailAddressDiffers));
    }

    [Theory]
    [InlineData(OidcEmailVerification.NotVerified, true, OidcLinkRefusal.EmailNotVerified)]
    [InlineData(OidcEmailVerification.NotVerified, false, OidcLinkRefusal.EmailNotVerified)]
    [InlineData(OidcEmailVerification.Missing, false, OidcLinkRefusal.EmailClaimMissing)]
    public async Task ProvisionOrUpdateAsync_ShouldGiveTheReasonOfTheClaimFirst_WhenTheAddressDiffersToo(
        OidcEmailVerification state, bool trust, OidcLinkRefusal reason)
    {
        var lookUp = LookUpReturning(Account(UserRole.Admin, subject: null, email: "kate@example.com"));

        var result = await ProvisionAsync(
            new OidcClaimsResult("subject-1", "\u212Aate@example.com", null, state), trust: trust, users: lookUp);

        result.Should().Be(OidcProvisioningResult.Refused(reason));
        await ShouldHaveWrittenNothingAsync(lookUp);
    }

    [Fact]
    public async Task ProvisionOrUpdateAsync_ShouldReturnNoUserAndNoLink_WhenTheAccountIsDeletedBeforeTheLinkIsWritten()
    {
        // The substitute's writes answer false: no such user any more.
        var lookUp = LookUpReturning(Account(UserRole.Admin, subject: null));

        var result = await ProvisionAsync(new OidcClaimsResult("subject-1", Address, null, OidcEmailVerification.Verified), users: lookUp);

        result.Should().Be(OidcProvisioningResult.NoUser);
        await lookUp.DidNotReceiveWithAnyArgs().CreateAsync(default!, default);
    }

    // --- An account already linked to the token's subject ---

    [Theory]
    [MemberData(nameof(EveryState))]
    public async Task ProvisionOrUpdateAsync_ShouldReturnTheLinkedAccount_WhenTheSubjectMatches(
        OidcEmailVerification state, bool trust, bool autoCreate)
    {
        var account = await AddAsync(UserRole.Admin, subject: "subject-linked");

        foreach (var address in new[] { Address, "elsewhere@example.com" })
        {
            var result = await ProvisionAsync(new OidcClaimsResult("subject-linked", address, null, state), autoCreate, trust);

            result.User!.UserId.Should().Be(account.UserId);
            (result.Link, result.Refusal).Should().Be(((OidcAccountLink?)null, (OidcLinkRefusal?)null));
            var stored = await StoredAsync(account);
            (stored.OidcSubject, stored.AuthProvider, stored.Email).Should().Be(("subject-linked", "oidc", Address));
        }
    }

    // --- The stored flag speaks of the stored address ---

    [Theory]
    [InlineData(Address, OidcEmailVerification.Verified, false, true)]
    [InlineData("PERSON@Example.com", OidcEmailVerification.Verified, false, true)]
    [InlineData("person@other.example", OidcEmailVerification.Verified, false, false)]
    [InlineData("per\u017Fon@example.com", OidcEmailVerification.Verified, false, false)]
    [InlineData(Address, OidcEmailVerification.Missing, true, false)]
    [InlineData(Address, OidcEmailVerification.Missing, false, false)]
    [InlineData(Address, OidcEmailVerification.NotVerified, true, false)]
    public async Task ProvisionOrUpdateAsync_ShouldRaiseTheFlagOnlyForAVerifiedStoredAddress_WhenTheSubjectMatches(
        string claimed, OidcEmailVerification state, bool trust, bool expected)
    {
        var account = await AddAsync(UserRole.Admin, subject: "subject-linked");

        var result = await ProvisionAsync(new OidcClaimsResult("subject-linked", claimed, null, state), trust: trust);

        result.User!.EmailVerified.Should().Be(expected);
        (await StoredAsync(account)).EmailVerified.Should().Be(expected);
    }

    [Theory]
    [InlineData(OidcEmailVerification.NotVerified, Address)]
    [InlineData(OidcEmailVerification.Missing, Address)]
    [InlineData(OidcEmailVerification.Verified, "person@other.example")]
    public async Task ProvisionOrUpdateAsync_ShouldNotLowerTheFlag_WhenALaterSignInSaysLess(OidcEmailVerification state, string claimed)
    {
        var account = await AddAsync(UserRole.Admin, subject: "subject-linked");
        await ProvisionAsync(new OidcClaimsResult("subject-linked", Address, null, OidcEmailVerification.Verified));

        var result = await ProvisionAsync(new OidcClaimsResult("subject-linked", claimed, null, state));

        result.User!.EmailVerified.Should().BeTrue();
        (await StoredAsync(account)).EmailVerified.Should().BeTrue();
    }

    // --- No account has the address ---

    [Theory]
    [MemberData(nameof(EveryState))]
    public async Task ProvisionOrUpdateAsync_ShouldCreateTheUserWithTheClaimedVerification_WhenNoAccountHoldsTheAddress(
        OidcEmailVerification state, bool trust, bool autoCreate)
    {
        var result = await ProvisionAsync(new OidcClaimsResult("subject-new", Address, null, state), autoCreate, trust);

        if (!autoCreate)
        {
            // The same refusal as when an account has the address; with an accepted address there is simply no user.
            result.Should().Be((state, trust) switch
            {
                (OidcEmailVerification.NotVerified, _) => OidcProvisioningResult.Refused(OidcLinkRefusal.EmailNotVerified),
                (OidcEmailVerification.Missing, false) => OidcProvisioningResult.Refused(OidcLinkRefusal.EmailClaimMissing),
                _ => OidcProvisioningResult.NoUser,
            });
            (await CountAsync()).Should().Be(0);
            return;
        }

        (result.Link, result.Refusal).Should().Be(((OidcAccountLink?)null, (OidcLinkRefusal?)null));
        var stored = await StoredAsync(result.User!);
        (stored.OidcSubject, stored.Role, stored.EmailVerified)
            .Should().Be(("subject-new", UserRole.Agent, state == OidcEmailVerification.Verified));
    }

    private Task<OidcProvisioningResult> ProvisionAsync(
        OidcClaimsResult claims, bool autoCreate = true, bool trust = false, IUserStore? users = null) =>
        new OidcUserProvisioningService(users ?? _users, new InMemoryTenantRoleStore(), Substitute.For<IRoleTemplateStore>(),
                new InMemoryUserRoleStore(), NullLogger<OidcUserProvisioningService>.Instance)
            .ProvisionOrUpdateAsync(Tenant, claims,
                new TenantAuthConfig
                {
                    TenantId = Tenant,
                    OidcEnabled = true,
                    OidcAutoCreateUsers = autoCreate,
                    OidcTrustEmailWithoutVerifiedClaim = trust,
                },
                CancellationToken.None);

    private static IUserStore LookUpReturning(User account)
    {
        var store = Substitute.For<IUserStore>();
        store.FindByOidcSubjectAsync(default, default!, default).ReturnsForAnyArgs((User?)null);
        store.GetByEmailAsync(default, default!, default).ReturnsForAnyArgs(account);
        return store;
    }

    private static async Task ShouldHaveWrittenNothingAsync(IUserStore store)
    {
        await store.DidNotReceiveWithAnyArgs().UpdateProfileAsync(default, default, default!, default, default);
        await store.DidNotReceiveWithAnyArgs().SetLastLoginAtAsync(default, default, default, default);
        await store.DidNotReceiveWithAnyArgs().CreateAsync(default!, default);
    }

    private async Task<User> StoredAsync(User user) =>
        (await _users.GetByIdAsync(user.TenantId, user.UserId, CancellationToken.None))!;

    private async Task<int> CountAsync() =>
        (await _users.ListAsync(new TenantId(Tenant), new PagedQuery(), CancellationToken.None)).TotalCount;

    private async Task<User> AddAsync(UserRole role, string? subject, string email = Address, bool emailVerified = false)
    {
        var user = Account(role, subject, email, emailVerified);
        await _users.CreateAsync(user, CancellationToken.None);
        return user;
    }

    private static User Account(UserRole role, string? subject, string email = Address, bool emailVerified = false) => new()
    {
        UserId = EntityId.New(),
        TenantId = new TenantId(Tenant),
        Email = email,
        DisplayName = "Person",
        Role = role,
        Status = UserStatus.Active,
        CreatedAt = DateTimeOffset.UtcNow,
        AuthProvider = subject is null ? "local" : "oidc",
        OidcSubject = subject,
        EmailVerified = emailVerified,
    };

    private static Task<OidcClaimsResult> ValidateAsync(string? emailVerifiedJson, string tokenIssuer, string discoveryIssuer) =>
        ValidateMembersAsync(
            $"\"sub\":\"subject-1\",\"email\":\"{Address}\"" + (emailVerifiedJson is null ? "" : $",\"email_verified\":{emailVerifiedJson}"),
            tokenIssuer, discoveryIssuer);

    /// <summary>Validates a signed token whose payload has <paramref name="members"/>, in that order, after the standard ones.</summary>
    private static async Task<OidcClaimsResult> ValidateMembersAsync(
        string members, string tokenIssuer = Authority, string discoveryIssuer = Authority)
    {
        using var rsa = RSA.Create(2048);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var payload =
            $"{{\"iss\":\"{tokenIssuer}\",\"aud\":\"{ClientId}\"," +
            $"\"nonce\":\"{Nonce}\",\"iat\":{now},\"nbf\":{now},\"exp\":{now + 600},{members}}}";
        var signingInput = Base64UrlEncoder.Encode("{\"alg\":\"RS256\",\"typ\":\"JWT\",\"kid\":\"k1\"}") + "." + Base64UrlEncoder.Encode(payload);
        var signature = rsa.SignData(System.Text.Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var idToken = signingInput + "." + Base64UrlEncoder.Encode(signature);

        var key = rsa.ExportParameters(false);
        var handler = new MockHttpHandler(new Dictionary<string, string>
        {
            [$"{Authority}/.well-known/openid-configuration"] = JsonSerializer.Serialize(
                new OidcDiscoveryDocument { Issuer = discoveryIssuer, JwksUri = $"{Authority}/jwks" },
                OidcJsonContext.Default.OidcDiscoveryDocument),
            [$"{Authority}/jwks"] = JsonSerializer.Serialize(
                new OidcJwksDocument
                {
                    Keys = [new OidcJwk { Kty = "RSA", Use = "sig", Kid = "k1", N = Base64UrlEncoder.Encode(key.Modulus!), E = Base64UrlEncoder.Encode(key.Exponent!) }],
                },
                OidcJsonContext.Default.OidcJwksDocument),
        });
        return await new OidcTokenExchangeService(new MockHttpClientFactory(handler), NullLogger<OidcTokenExchangeService>.Instance)
            .ValidateIdTokenAsync(idToken, Authority, ClientId, Nonce, CancellationToken.None);
    }
}
