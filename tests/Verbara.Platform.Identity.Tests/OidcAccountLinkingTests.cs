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
    /// The address is the token's <c>email</c> member. One that the token carries in another form is read, because a linked
    /// account signs in with any address, and changes nothing in how <c>email_verified</c> is read: that it links no account
    /// is <see cref="SignIn_ShouldLinkNoAccount_WhenTheAddressIsNotOneTextValueOrIsBlank"/>.
    /// </summary>
    [Theory]
    [InlineData("\"email\":\"me@example.com\",\"email_verified\":true", "me@example.com", OidcEmailVerification.Verified)]
    [InlineData(EmailUri + ",\"email\":\"me@example.com\",\"email_verified\":true", "me@example.com", OidcEmailVerification.Verified)]
    [InlineData("\"email\":\"me@example.com\",\"email_verified\":true," + EmailUri, "me@example.com", OidcEmailVerification.Verified)]
    [InlineData(EmailUri + ",\"email\":\"me@example.com\"", "me@example.com", OidcEmailVerification.Missing)]
    [InlineData(EmailUri + ",\"email_verified\":true", "other@example.com", OidcEmailVerification.Verified)]
    [InlineData(EmailUri, "other@example.com", OidcEmailVerification.Missing)]
    [InlineData("\"email\":[\"other@example.com\",\"me@example.com\"],\"email_verified\":true", "other@example.com", OidcEmailVerification.Verified)]
    [InlineData("\"email\":[\"me@example.com\"],\"email_verified\":true", "me@example.com", OidcEmailVerification.Verified)]
    [InlineData("\"email\":[\"other@example.com\",\"me@example.com\"]", "other@example.com", OidcEmailVerification.Missing)]
    [InlineData("\"email\":\"other@example.com\",\"e\\u006dail\":\"me@example.com\"", "me@example.com", OidcEmailVerification.Missing)]
    [InlineData("\"email\":\"me@example.com\",\"email_verified\":true,\"email_verified\":false", "me@example.com", OidcEmailVerification.NotVerified)]
    [InlineData("\"email\":\"me@example.com\",\"email_verified\":true,\"email\\u005fverified\":null", "me@example.com", OidcEmailVerification.NotVerified)]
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
    [InlineData("\"sub\":0", "0")]
    [InlineData("\"sub\":-5", "-5")]
    [InlineData("\"sub\":9223372036854775807", "9223372036854775807")]
    [InlineData("\"sub\":9223372036854775808", "9223372036854775808")]
    [InlineData("\"sub\":110169484474386276334", "110169484474386276334")]
    [InlineData("\"sub\":110169484474386276335", "110169484474386276335")]
    [InlineData("\"sub\":\"110169484474386276334\"", "110169484474386276334")]
    [InlineData("\"sub\":\"1e3\"", "1e3")]
    [InlineData("\"sub\":\" subject-1 \"", " subject-1 ")]
    [InlineData("\"sub\":\"a\\u0062\\\"\\/\\u00e9\"", "ab\"/\u00E9")]
    [InlineData("\"s\\u0075b\":\"subject-1\"", "subject-1")]
    [InlineData("\"s\\u0075b\":110169484474386276334", "110169484474386276334")]
    [InlineData("\"act\":{\"sub\":\"other\"},\"sub\":\"subject-1\",\"ext\":{\"sub\":\"other\"}", "subject-1")]
    [InlineData("\"Sub\":\"other\",\"sub\":\"subject-1\",\"SUB\":\"other\"", "subject-1")]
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

    /// <summary>A JSON number is a subject only when it is an integer written with its digits.</summary>
    [Theory]
    [InlineData("1.5")]
    [InlineData("1.0")]
    [InlineData("1e3")]
    [InlineData("1E+20")]
    [InlineData("110169484474386276334.0")]
    public async Task ValidateIdTokenAsync_ShouldThrow_WhenTheSubjectIsANumberWithAFractionOrAnExponent(string json)
    {
        var act = () => ValidateMembersAsync($"\"sub\":{json},\"email\":\"me@example.com\"");

        await act.Should().ThrowAsync<SecurityTokenValidationException>().WithMessage("*sub*");
    }

    /// <summary>RFC 7519, section 4: a parser refuses a repeated member or takes the last one. The last one counts here, whatever its form.</summary>
    [Theory]
    [InlineData("\"sub\":\"other\",\"sub\":\"subject-1\"")]
    [InlineData("\"sub\":\"other\",\"s\\u0075b\":\"subject-1\"")]
    [InlineData("\"s\\u0075b\":\"other\",\"sub\":\"subject-1\"")]
    [InlineData("\"sub\":7,\"sub\":\"subject-1\"")]
    public async Task ValidateIdTokenAsync_ShouldReadTheLastSubject_WhenTheTokenRepeatsIt(string members)
    {
        var claims = await ValidateMembersAsync(members + ",\"email\":\"me@example.com\"");

        claims.Subject.Should().Be("subject-1");
    }

    [Theory]
    [InlineData("\"sub\":\"subject-1\",\"sub\":\"\"")]
    [InlineData("\"sub\":\"subject-1\",\"sub\":null")]
    [InlineData("\"sub\":\"subject-1\",\"sub\":1.5")]
    public async Task ValidateIdTokenAsync_ShouldThrow_WhenTheLastSubjectIsNotOne(string members)
    {
        var act = () => ValidateMembersAsync(members + ",\"email\":\"me@example.com\"");

        await act.Should().ThrowAsync<SecurityTokenValidationException>().WithMessage("*sub*");
    }

    /// <summary>The token library refuses these payloads before any claim is read.</summary>
    [Theory]
    [InlineData("\"sub\":[\"other\",\"subject-1\"]")]
    [InlineData("\"sub\":[\"subject-1\"]")]
    [InlineData("\"sub\":{\"id\":\"subject-1\"}")]
    [InlineData("\"sub\":true")]
    [InlineData("\"sub\":false")]
    public async Task ValidateIdTokenAsync_ShouldThrow_WhenTheSubjectIsNotOneValue(string members)
    {
        var act = () => ValidateMembersAsync(members + ",\"email\":\"me@example.com\"");

        await act.Should().ThrowAsync<ArgumentException>();
    }

    // --- From the token to the account: an address that is not one text value, or is blank ---

    /// <summary>
    /// Such an address is no account's own, whatever the claim says and whatever the setting is. The reason is the first
    /// that applies: the claim is missing, the claim is not true, the address is not the account's. Accounts stored with
    /// the addresses in play, a blank one included, are all there to be found.
    /// </summary>
    [Theory]
    [InlineData(EmailUri, false, OidcLinkRefusal.EmailClaimMissing)]
    [InlineData(EmailUri, true, OidcLinkRefusal.EmailAddressDiffers)]
    [InlineData(EmailUri + ",\"email_verified\":true", false, OidcLinkRefusal.EmailAddressDiffers)]
    [InlineData(EmailUri + ",\"email_verified\":false", true, OidcLinkRefusal.EmailNotVerified)]
    [InlineData("\"email\":[\"other@example.com\"]", false, OidcLinkRefusal.EmailClaimMissing)]
    [InlineData("\"email\":[\"other@example.com\"]", true, OidcLinkRefusal.EmailAddressDiffers)]
    [InlineData("\"email\":[\"other@example.com\",\"me@example.com\"],\"email_verified\":true", true, OidcLinkRefusal.EmailAddressDiffers)]
    [InlineData("\"email\":[\"other@example.com\"],\"email_verified\":\"no\"", false, OidcLinkRefusal.EmailNotVerified)]
    [InlineData("\"email\":\"\"", false, OidcLinkRefusal.EmailClaimMissing)]
    [InlineData("\"email\":\"\"", true, OidcLinkRefusal.EmailAddressDiffers)]
    [InlineData("\"email\":\"\",\"email_verified\":true", false, OidcLinkRefusal.EmailAddressDiffers)]
    [InlineData("\"email\":\"  \",\"email_verified\":true", false, OidcLinkRefusal.EmailAddressDiffers)]
    [InlineData("\"email\":\"\\t\",\"email_verified\":true", false, OidcLinkRefusal.EmailAddressDiffers)]
    [InlineData("\"email\":\"\",\"email_verified\":false", true, OidcLinkRefusal.EmailNotVerified)]
    public async Task SignIn_ShouldLinkNoAccount_WhenTheAddressIsNotOneTextValueOrIsBlank(string members, bool trust, OidcLinkRefusal reason)
    {
        var claims = await ValidateMembersAsync("\"sub\":\"subject-1\"," + members);

        // The same answer whether or not an account has the address.
        (await ProvisionAsync(claims, autoCreate: false, trust)).Should().Be(OidcProvisioningResult.Refused(reason));

        var accounts = new List<User>();
        foreach (var email in new[] { "other@example.com", "me@example.com", "", "  ", "\t" })
            accounts.Add(await AddAsync(UserRole.Admin, subject: null, email));

        foreach (var autoCreate in new[] { true, false })
            (await ProvisionAsync(claims, autoCreate, trust)).Should().Be(OidcProvisioningResult.Refused(reason));

        foreach (var account in accounts)
            (await StoredAsync(account)).Should().BeEquivalentTo(account, because: "a refused link writes nothing");
        (await CountAsync()).Should().Be(accounts.Count);
    }

    [Theory]
    [InlineData("\"email\":[\"other@example.com\"],\"email_verified\":true", "other@example.com")]
    [InlineData(EmailUri + ",\"email_verified\":true", "other@example.com")]
    [InlineData("\"email\":\"\",\"email_verified\":true", "")]
    [InlineData("\"email\":\" \",\"email_verified\":true", " ")]
    public async Task SignIn_ShouldNotRaiseTheFlag_WhenTheAddressIsNotOneTextValueOrIsBlank(string members, string stored)
    {
        var linked = await AddAsync(UserRole.Admin, subject: "subject-1", email: stored);

        var signedIn = await ProvisionAsync(await ValidateMembersAsync("\"sub\":\"subject-1\"," + members));

        signedIn.User!.UserId.Should().Be(linked.UserId, because: "a linked account signs in whatever the address");
        (await StoredAsync(linked)).EmailVerified.Should().BeFalse();

        await _users.DeleteAsync(linked.TenantId, linked.UserId, CancellationToken.None);
        var created = await ProvisionAsync(await ValidateMembersAsync("\"sub\":\"subject-2\"," + members));

        (await StoredAsync(created.User!)).EmailVerified.Should().BeFalse();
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
        {
            foreach (var autoCreate in new[] { true, false })
            {
                foreach (var linked in new[] { null, "subject-linked" })
                {
                    data.Add(OidcEmailVerification.NotVerified, false, OidcLinkRefusal.EmailNotVerified, role, autoCreate, linked);
                    data.Add(OidcEmailVerification.NotVerified, true, OidcLinkRefusal.EmailNotVerified, role, autoCreate, linked);
                    data.Add(OidcEmailVerification.Missing, false, OidcLinkRefusal.EmailClaimMissing, role, autoCreate, linked);
                }
            }
        }

        return data;
    }

    /// <summary>Every state of the claim, with the tenant's setting and its creation of users on and off.</summary>
    public static TheoryData<OidcEmailVerification, bool, bool> EveryState()
    {
        var data = new TheoryData<OidcEmailVerification, bool, bool>();
        foreach (var state in Enum.GetValues<OidcEmailVerification>())
        {
            foreach (var trust in new[] { false, true })
            {
                foreach (var autoCreate in new[] { true, false })
                {
                    data.Add(state, trust, autoCreate);
                }
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(RefusedStates))]
    public async Task ProvisionOrUpdateAsync_ShouldRefuseAndLeaveTheAccountAsItWas_WhenTheAddressIsNotVerified(
        OidcEmailVerification state, bool trust, OidcLinkRefusal reason, UserRole role, bool autoCreate, string? linked)
    {
        var account = await AddAsync(role, linked);

        var result = await ProvisionAsync(new OidcClaimsResult("subject-1", Address, "Another Name", state) { EmailIsOneText = true }, autoCreate, trust);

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

        var result = await ProvisionAsync(new OidcClaimsResult("subject-1", Address, null, state) { EmailIsOneText = true }, autoCreate, trust);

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

        var result = await ProvisionAsync(new OidcClaimsResult("subject-1", Address, null, OidcEmailVerification.Missing) { EmailIsOneText = true }, trust: true);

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

        var result = await ProvisionAsync(new OidcClaimsResult("subject-1", claimed, null, OidcEmailVerification.Verified) { EmailIsOneText = true });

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

        var result = await ProvisionAsync(new OidcClaimsResult("subject-1", claimed, null, state) { EmailIsOneText = true }, trust: trust, users: lookUp);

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
            new OidcClaimsResult("subject-1", "\u212Aate@example.com", null, state) { EmailIsOneText = true }, trust: trust, users: lookUp);

        result.Should().Be(OidcProvisioningResult.Refused(reason));
        await ShouldHaveWrittenNothingAsync(lookUp);
    }

    [Fact]
    public async Task ProvisionOrUpdateAsync_ShouldReturnNoUserAndNoLink_WhenTheAccountIsDeletedBeforeTheLinkIsWritten()
    {
        // The substitute's writes answer false: no such user any more.
        var lookUp = LookUpReturning(Account(UserRole.Admin, subject: null));

        var result = await ProvisionAsync(new OidcClaimsResult("subject-1", Address, null, OidcEmailVerification.Verified) { EmailIsOneText = true }, users: lookUp);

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
            var result = await ProvisionAsync(new OidcClaimsResult("subject-linked", address, null, state) { EmailIsOneText = true }, autoCreate, trust);

            result.User!.UserId.Should().Be(account.UserId);
            result.Link.Should().BeNull();
            result.Refusal.Should().BeNull();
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

        var result = await ProvisionAsync(new OidcClaimsResult("subject-linked", claimed, null, state) { EmailIsOneText = true }, trust: trust);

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
        await ProvisionAsync(new OidcClaimsResult("subject-linked", Address, null, OidcEmailVerification.Verified) { EmailIsOneText = true });

        var result = await ProvisionAsync(new OidcClaimsResult("subject-linked", claimed, null, state) { EmailIsOneText = true });

        result.User!.EmailVerified.Should().BeTrue();
        (await StoredAsync(account)).EmailVerified.Should().BeTrue();
    }

    // --- No account has the address ---

    [Theory]
    [MemberData(nameof(EveryState))]
    public async Task ProvisionOrUpdateAsync_ShouldCreateTheUserWithTheClaimedVerification_WhenNoAccountHoldsTheAddress(
        OidcEmailVerification state, bool trust, bool autoCreate)
    {
        var result = await ProvisionAsync(new OidcClaimsResult("subject-new", Address, null, state) { EmailIsOneText = true }, autoCreate, trust);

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

        result.Link.Should().BeNull();
        result.Refusal.Should().BeNull();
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
        User? nobody = null;
        store.FindByOidcSubjectAsync(default, default!, default).ReturnsForAnyArgs(nobody);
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
