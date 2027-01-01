using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Api.Tests.Logging;
using Verbara.Platform.Core;
using Verbara.Platform.Identity;
using Verbara.Platform.Identity.Mfa;
using Verbara.Platform.Identity.OidcTokenExchange;
using Verbara.Platform.Storage.InMemory;
using Verbara.Sdk.Pro.Licensing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using NSubstitute;

namespace Verbara.Platform.Api.Tests.Auth;

/// <summary>
/// A whole sign-in through the real host: login endpoint, state cookie, code exchange, ID-token validation,
/// provisioning, MFA gate and token issuance run as shipped, over the in-memory stores. Only the identity
/// provider's HTTP side is replaced, by a test issuer that signs its ID tokens with its own key.
/// </summary>
public sealed class OidcAccountLinkingCallbackTests
{
    private const string Address = "kate@linking.test";

    // U+212A (KELVIN SIGN) lower-cases to an ASCII k: another address, which the cache's look-up equates with Address.
    private const string LookAlikeAddress = "\u212Aate@linking.test";
    private const string Refusal = $"/login#oidc_refused&code=oidc-email-not-verified&tenant_id={Factory.TenantId}";

    [Theory]
    [InlineData("false", UserRole.Admin, false, false, UserStatus.Active)]
    [InlineData(null, UserRole.Admin, false, false, UserStatus.Active)]
    [InlineData("\"false\"", UserRole.Agent, false, false, UserStatus.Active)]
    [InlineData(null, UserRole.Agent, false, false, UserStatus.Active)]
    [InlineData("false", UserRole.Admin, true, false, UserStatus.Active)]
    [InlineData("false", UserRole.Admin, false, true, UserStatus.Active)]
    [InlineData("false", UserRole.Admin, false, false, UserStatus.Suspended)]
    public async Task OidcCallback_ShouldLeaveTheLocalAccountUnlinked_WhenTheEmailIsNotVerified(
        string? emailVerified, UserRole role, bool mfaEnabled, bool policyRequiresMfa, UserStatus status)
    {
        using var factory = new Factory(policyRequiresMfa);
        var account = await factory.AddAccountAsync(role, mfaEnabled, status);

        var outcome = await factory.SignInAsync("subject-1", Address, emailVerified);

        var seen = await factory.DescribeAsync(outcome, account);
        seen.Should().Be("302 oidc_refused | me: not called | subject= provider=local", because: "the whole answer was [{0}]", seen);
    }

    [Fact]
    public async Task OidcCallback_ShouldRefuseEverySignInOfTheSubject_WhenTheEmailIsNeverVerified()
    {
        using var factory = new Factory();
        var account = await factory.AddAccountAsync(UserRole.Admin);

        await factory.SignInAsync("subject-1", Address, "false");
        // The second sign-in brings another address: only the subject can find the account.
        var second = await factory.SignInAsync("subject-1", "elsewhere@linking.test", "false", autoCreate: false);

        var seen = await factory.DescribeAsync(second, account);
        seen.Should().Be("302 oidc_refused | me: not called | subject= provider=local", because: "the whole answer was [{0}]", seen);
    }

    [Theory]
    [InlineData("true")]
    [InlineData("\"true\"")]
    public async Task OidcCallback_ShouldLinkTheAccountAndIssueTokens_WhenTheEmailIsVerified(string emailVerified)
    {
        using var factory = new Factory();
        var account = await factory.AddAccountAsync(UserRole.Admin);

        var outcome = await factory.SignInAsync("subject-1", Address, emailVerified);

        var seen = await factory.DescribeAsync(outcome, account);
        seen.Should().Be("302 oidc_callback | me: 200 same account | subject=subject-1 provider=oidc", because: "the whole answer was [{0}]", seen);
    }

    [Theory]
    [InlineData("false")]
    [InlineData(null)]
    public async Task OidcCallback_ShouldSignInTheLinkedAccount_WhenTheSubjectMatches(string? emailVerified)
    {
        using var factory = new Factory();
        var account = await factory.AddAccountAsync(UserRole.Admin, subject: "subject-1");

        var outcome = await factory.SignInAsync("subject-1", Address, emailVerified);

        var seen = await factory.DescribeAsync(outcome, account);
        seen.Should().Be("302 oidc_callback | me: 200 same account | subject=subject-1 provider=oidc", because: "the whole answer was [{0}]", seen);
    }

    [Theory]
    [InlineData("false")]
    [InlineData(null)]
    [InlineData("true")]
    public async Task OidcCallback_ShouldCreateAnAgent_WhenNoAccountHoldsTheAddress(string? emailVerified)
    {
        using var factory = new Factory();

        var outcome = await factory.SignInAsync("subject-1", Address, emailVerified);

        outcome.Location.Should().Contain("#oidc_callback").And.Contain("role=agent");
        var created = await factory.Users.FindByOidcSubjectAsync(new TenantId(Factory.TenantId), "subject-1", CancellationToken.None);
        created!.EmailVerified.Should().Be(emailVerified == "true");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OidcCallback_ShouldNotMatchTheAccount_WhenTheVerifiedAddressIsAnotherOne(bool accountWasJustRead)
    {
        using var factory = new Factory();
        var account = await factory.AddAccountAsync(UserRole.Admin);
        if (accountWasJustRead)
            await factory.Users.GetByEmailAsync(account.TenantId, Address, CancellationToken.None);

        await factory.SignInAsync("subject-1", LookAlikeAddress, "true");

        (await factory.StoredAsync(account)).OidcSubject.Should().BeNull();
    }

    [Fact]
    public async Task OidcCallback_ShouldReturnToTheConsoleWithTheCodeAlone_WhenTheLinkIsRefused()
    {
        using var factory = new Factory();
        await factory.AddAccountAsync(UserRole.Admin, mfaEnabled: true);

        var outcome = await factory.SignInAsync("subject-1", Address, "false");

        // The whole answer: the only cookie is the flow's own, being deleted.
        outcome.Should().Be(new Outcome(HttpStatusCode.Redirect, Refusal, "oidc_state=", Body: ""));
        outcome.ToString().Should().NotContain("linking.test", because: "the answer names no address");
    }

    [Theory]
    [InlineData("false", false)]
    [InlineData("false", true)]
    [InlineData(null, false)]
    public async Task OidcCallback_ShouldAnswerTheSame_WhenCreationIsOffWithOrWithoutAnAccount(string? emailVerified, bool trust)
    {
        using var factory = new Factory(trust: trust);
        await factory.AddAccountAsync(UserRole.Admin);

        var withAccount = await factory.SignInAsync("subject-1", Address, emailVerified, autoCreate: false);
        var withoutAccount = await factory.SignInAsync("subject-1", "nobody@linking.test", emailVerified, autoCreate: false);

        withAccount.Location.Should().Be(Refusal);
        withoutAccount.Should().Be(withAccount);
        (await factory.Users.GetByEmailAsync(new TenantId(Factory.TenantId), "nobody@linking.test", CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task OidcCallback_ShouldAnswer401_WhenCreationIsOffAndNoAccountHoldsTheVerifiedAddress()
    {
        using var factory = new Factory();

        var outcome = await factory.SignInAsync("subject-1", Address, "true", autoCreate: false);

        outcome.Status.Should().Be(HttpStatusCode.Unauthorized);
        outcome.Location.Should().BeNull();
        (await factory.EventsAsync()).Should().Equal("oidc_login_failure user= {}");
        (await factory.Users.GetByEmailAsync(new TenantId(Factory.TenantId), Address, CancellationToken.None)).Should().BeNull();
    }

    [Theory]
    [InlineData(null, false, Address, "email_claim_missing")]
    [InlineData(null, false, LookAlikeAddress, "email_claim_missing")]
    [InlineData("false", false, Address, "email_not_verified")]
    [InlineData("false", true, Address, "email_not_verified")]
    [InlineData("null", true, Address, "email_not_verified")]
    [InlineData("false", true, LookAlikeAddress, "email_not_verified")]
    [InlineData("true", false, LookAlikeAddress, "email_address_differs")]
    [InlineData(null, true, LookAlikeAddress, "email_address_differs")]
    public async Task OidcCallback_ShouldRecordTheFirstReasonThatApplies_WhenTheLinkIsRefused(
        string? emailVerified, bool trust, string claimed, string reason)
    {
        using var capture = new LogRecordCapture();
        using var factory = new Factory(trust: trust, capture: capture);
        var account = await factory.AddAccountAsync(UserRole.Admin);
        await factory.Users.GetByEmailAsync(account.TenantId, Address, CancellationToken.None); // now cached

        var outcome = await factory.SignInAsync("subject-1", claimed, emailVerified);

        outcome.Location.Should().Be(Refusal, because: "the person gets one code whatever the reason");
        (await factory.EventsAsync()).Should().Equal($"oidc_login_failure user= {{\"reason\":\"{reason}\"}}");

        var warning = capture.RecordsContaining(reason).Should().ContainSingle().Subject;
        warning.Level.Should().Be(LogLevel.Warning);
        warning.Message.Should().Contain(Factory.TenantId).And.Contain("oidcTrustEmailWithoutVerifiedClaim");
        warning.Contains("linking.test").Should().BeFalse(because: "the log names no address");
        warning.Contains("subject-1").Should().BeFalse();
    }

    [Theory]
    [InlineData("true", false, null, "verified", "false")]
    [InlineData("true", true, null, "verified", "false")]
    [InlineData(null, true, null, "trusted", "false")]
    [InlineData("true", false, "subject-0", "verified", "true")]
    [InlineData(null, true, "subject-0", "trusted", "true")]
    public async Task OidcCallback_ShouldRecordTheLink_WhenTheAccountIsLinked(
        string? emailVerified, bool trust, string? linked, string basis, string replaced)
    {
        using var factory = new Factory(trust: trust);
        var account = await factory.AddAccountAsync(UserRole.Admin, subject: linked);

        await factory.SignInAsync("subject-1", Address, emailVerified);

        (await factory.EventsAsync()).Should().BeEquivalentTo(
            $"oidc_account_linked user={account.UserId.Value} {{\"email_basis\":\"{basis}\",\"replaced_subject\":\"{replaced}\"}}",
            $"oidc_login_success user={account.UserId.Value} {{}}");
    }

    [Fact]
    public async Task OidcCallback_ShouldRecordTheLink_WhenTheLinkedAccountMayNotSignIn()
    {
        using var factory = new Factory();
        var account = await factory.AddAccountAsync(UserRole.Admin, status: UserStatus.Suspended);

        var outcome = await factory.SignInAsync("subject-1", Address, "true");

        outcome.Status.Should().Be(HttpStatusCode.Unauthorized);
        (await factory.EventsAsync()).Should().Contain(
            $"oidc_account_linked user={account.UserId.Value} {{\"email_basis\":\"verified\",\"replaced_subject\":\"false\"}}");
    }

    [Theory]
    [InlineData("subject-1")]
    [InlineData(null)]
    public async Task OidcCallback_ShouldRecordNoLink_WhenTheAccountIsAlreadyLinkedOrIsNew(string? linked)
    {
        using var factory = new Factory();
        if (linked is not null)
            await factory.AddAccountAsync(UserRole.Admin, subject: linked);

        await factory.SignInAsync("subject-1", Address, "true");

        (await factory.EventsAsync()).Should().ContainSingle().Which.Should().StartWith("oidc_login_success ");
    }

    [Fact]
    public async Task OidcCallback_ShouldNeitherLinkNorLockTheAccount_WhenRefusedSignInsAreRepeated()
    {
        const string password = "Burst-Passw0rd!";
        using var factory = new Factory(); // a lockout threshold of 5
        var account = await factory.AddAccountAsync(UserRole.Admin, password: password);

        for (var i = 0; i < 20; i++)
        {
            var outcome = await factory.SignInAsync("subject-1", Address, "false");
            outcome.Location.Should().Be(Refusal, because: "sign-in {0} is refused like the first", i + 1);
        }

        var stored = await factory.StoredAsync(account);
        const string reason = "a refused link writes nothing to the account";
        (stored.AuthProvider, stored.FailedLoginAttempts).Should().Be(("local", 0), reason);
        stored.OidcSubject.Should().BeNull(reason);
        stored.LockedUntil.Should().BeNull(reason);
        stored.LastLoginAt.Should().BeNull(reason);
        stored.UpdatedAt.Should().BeNull(reason);
        (await factory.PasswordSignInAsync(password)).Should().Be(HttpStatusCode.OK);
    }

    /// <summary>The callback's whole answer; a cookie is listed without its attributes.</summary>
    private sealed record Outcome(HttpStatusCode Status, string? Location, string Cookies, string Body);

    private sealed class Factory(
        bool policyRequiresMfa = false, bool trust = false, LogRecordCapture? capture = null) : WebApplicationFactory<Program>
    {
        public const string TenantId = "oidc-linking-tenant";
        private const string Authority = "https://idp.linking.test";
        private const string ClientId = "verbara-console";

        private readonly TestIssuer _issuer = new(Authority, ClientId);
        private bool _autoCreate = true;

        public IUserStore Users => Services.GetRequiredService<IUserStore>();

        public async Task<User> AddAccountAsync(
            UserRole role, bool mfaEnabled = false, UserStatus status = UserStatus.Active, string? subject = null,
            string? password = null)
        {
            Services.GetRequiredKeyedService<IUserStore>(AuthHotpathCacheKeys.UserStoreInner).Should().BeOfType<InMemoryUserStore>();
            Users.Should().BeOfType<CachedUserStore>();
            var user = new User
            {
                UserId = EntityId.New(),
                TenantId = new TenantId(TenantId),
                Email = Address,
                DisplayName = "Kate",
                Role = role,
                Status = status,
                CreatedAt = DateTimeOffset.UtcNow,
                MfaEnabled = mfaEnabled,
                MfaSecret = mfaEnabled ? "JBSWY3DPEHPK3PXP" : null,
                MfaConfirmedAt = mfaEnabled ? DateTimeOffset.UtcNow : null,
                AuthProvider = subject is null ? "local" : "oidc",
                OidcSubject = subject,
                PasswordHash = password is null ? null : PasswordService.HashPassword(password),
            };
            await Users.CreateAsync(user, CancellationToken.None);
            return user;
        }

        public async Task<User> StoredAsync(User account) =>
            (await Services.GetRequiredKeyedService<IUserStore>(AuthHotpathCacheKeys.UserStoreInner)
                .GetByIdAsync(account.TenantId, account.UserId, CancellationToken.None))!;

        public async Task<Outcome> SignInAsync(string subject, string email, string? emailVerifiedJson, bool autoCreate = true)
        {
            _autoCreate = autoCreate;
            using var client = CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
            using var login = await client.GetAsync($"/api/v1/auth/oidc/login?tenant_id={TenantId}&return_url=%2Flogin");
            login.StatusCode.Should().Be(HttpStatusCode.Redirect, await login.Content.ReadAsStringAsync());
            var query = System.Web.HttpUtility.ParseQueryString(login.Headers.Location!.Query);
            _issuer.Issue(subject, email, emailVerifiedJson, query["nonce"]!);

            using var request = new HttpRequestMessage(
                HttpMethod.Get, $"/api/auth/oidc/callback?code=code&state={Uri.EscapeDataString(query["state"]!)}");
            request.Headers.Add("Cookie", login.Headers.GetValues("Set-Cookie")
                .Select(c => c.Split(';')[0]).Single(c => c.StartsWith("oidc_state=", StringComparison.Ordinal)));
            using var response = await client.SendAsync(request);
            var cookies = response.Headers.TryGetValues("Set-Cookie", out var set) ? set.Select(c => c.Split(';')[0]) : [];
            return new Outcome(
                response.StatusCode, response.Headers.Location?.OriginalString, string.Join(' ', cookies),
                await response.Content.ReadAsStringAsync());
        }

        /// <summary>The tenant's authentication events: type, user and details.</summary>
        public async Task<IReadOnlyList<string>> EventsAsync() =>
            [.. (await Services.GetRequiredService<IAuthEventStore>().ListByTenantAsync(TenantId, 1, 100, CancellationToken.None))
                .Items.Select(e => $"{e.EventType} user={e.UserId} {e.Details?.RootElement.GetRawText() ?? "{}"}")];

        public async Task<HttpStatusCode> PasswordSignInAsync(string password)
        {
            using var client = CreateClient();
            using var response = await client.PostAsJsonAsync(
                "/api/v1/auth/login", new { tenantId = TenantId, email = Address, password });
            return response.StatusCode;
        }

        /// <summary>The callback's answer, whose account its access token opens, and what is stored.</summary>
        public async Task<string> DescribeAsync(Outcome outcome, User account)
        {
            var fragment = outcome.Location?.Split('#') is [_, var f] ? f.Split('&') : [];
            var token = fragment.SingleOrDefault(p => p.StartsWith("access_token=", StringComparison.Ordinal))?["access_token=".Length..];
            var me = "not called";
            if (token is not null)
            {
                using var client = CreateClient();
                using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/users/me");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Uri.UnescapeDataString(token));
                using var response = await client.SendAsync(request);
                var body = await response.Content.ReadAsStringAsync();
                me = $"{(int)response.StatusCode} {(body.Contains(account.UserId.Value, StringComparison.Ordinal) ? "same account" : body)}";
            }

            var stored = await StoredAsync(account);
            return $"{(int)outcome.Status} {(fragment.Length > 0 ? fragment[0] : "none")} | me: {me} | subject={stored.OidcSubject} provider={stored.AuthProvider}";
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureAppConfiguration(config => config.AddInMemoryCollection(
                new Dictionary<string, string?> { ["Platform:PublicBaseUrl"] = "https://console.linking.test" }));
            if (capture is not null)
                builder.ConfigureLogging(logging => logging.AddProvider(capture));
        }

        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            TestHostKeyDirectory.UseOwnKeyDirectory(builder);
            builder.ConfigureServices(services =>
            {
                AuthenticatedPlatformApiFactory.StubVerbaraHostedServices(services);
                services.AddAllProFeaturesLicensed();
                if (!services.Any(d => d.ServiceType == typeof(byte[])))
                    services.AddSingleton<byte[]>([]);
                AuthenticatedPlatformApiFactory.RegisterInMemoryStores(services);

                var authConfig = Substitute.For<ITenantAuthConfigStore>();
                authConfig.GetAsync(TenantId, Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult<TenantAuthConfig?>(
                    new TenantAuthConfig
                    {
                        TenantId = TenantId,
                        OidcEnabled = true,
                        OidcAuthority = Authority,
                        OidcClientId = ClientId,
                        OidcClientSecret = "client-secret",
                        OidcAutoCreateUsers = _autoCreate,
                        OidcTrustEmailWithoutVerifiedClaim = trust,
                        LockoutThreshold = 5,
                    }));
                Replace(services, authConfig);

                var mfaPolicy = Substitute.For<IMfaPolicyEvaluator>();
                mfaPolicy.RequiresMfaAsync(Arg.Any<string>(), Arg.Any<UserRole>(), Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult(policyRequiresMfa));
                Replace(services, mfaPolicy);

                services.AddHttpClient("oidc").ConfigurePrimaryHttpMessageHandler(() => new IssuerHandler(_issuer));
            });

            var host = base.CreateHost(builder);
            AuthenticatedPlatformApiFactory.SeedEnterpriseFeatureGate(host.Services, TenantId);
            AuthenticatedPlatformApiFactory.SeedEnterpriseFeatureGate(host.Services, "localhost");
            AuthenticatedPlatformApiFactory.SeedTestCustomerTenant(host.Services, TenantId);
            return host;
        }

        private static void Replace<T>(IServiceCollection services, T instance) where T : class
        {
            foreach (var descriptor in services.Where(d => d.ServiceType == typeof(T) && !d.IsKeyedService).ToList())
                services.Remove(descriptor);
            services.AddSingleton(instance);
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
                _issuer.Dispose();
        }
    }

    /// <summary>An identity provider with its own signing key; it answers the last token it issued.</summary>
    private sealed class TestIssuer(string authority, string clientId) : IDisposable
    {
        private readonly RSA _rsa = RSA.Create(2048);
        private string _idToken = "";

        public void Issue(string subject, string email, string? emailVerifiedJson, string nonce)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var claim = emailVerifiedJson is null ? "" : $",\"email_verified\":{emailVerifiedJson}";
            var payload =
                $"{{\"iss\":\"{authority}\",\"aud\":\"{clientId}\",\"sub\":\"{subject}\",\"email\":\"{email}\"," +
                $"\"nonce\":\"{nonce}\",\"iat\":{now},\"nbf\":{now},\"exp\":{now + 600}{claim}}}";
            var input = Base64UrlEncoder.Encode("{\"alg\":\"RS256\",\"typ\":\"JWT\",\"kid\":\"k1\"}") + "." + Base64UrlEncoder.Encode(payload);
            var signature = _rsa.SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            _idToken = input + "." + Base64UrlEncoder.Encode(signature);
        }

        public string? Answer(Uri uri)
        {
            var key = _rsa.ExportParameters(false);
            return uri.AbsoluteUri[authority.Length..] switch
            {
                "/.well-known/openid-configuration" => JsonSerializer.Serialize(
                    new OidcDiscoveryDocument { Issuer = authority, TokenEndpoint = $"{authority}/token", JwksUri = $"{authority}/jwks" },
                    OidcJsonContext.Default.OidcDiscoveryDocument),
                "/jwks" => JsonSerializer.Serialize(
                    new OidcJwksDocument
                    {
                        Keys = [new OidcJwk { Kty = "RSA", Use = "sig", Kid = "k1", N = Base64UrlEncoder.Encode(key.Modulus!), E = Base64UrlEncoder.Encode(key.Exponent!) }],
                    },
                    OidcJsonContext.Default.OidcJwksDocument),
                "/token" => JsonSerializer.Serialize(
                    new OidcTokenResponse { IdToken = _idToken, AccessToken = "provider-token" },
                    OidcJsonContext.Default.OidcTokenResponse),
                _ => null,
            };
        }

        public void Dispose() => _rsa.Dispose();
    }

    private sealed class IssuerHandler(TestIssuer issuer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(Reply(issuer.Answer(request.RequestUri!)));

        private static HttpResponseMessage Reply(string? body) =>
            body is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
