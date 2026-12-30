using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Verbara.Platform.Api.Services;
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
        seen.Should().Be("401 none | me: not called | subject= provider=local", because: "the whole answer was [{0}]", seen);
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
        seen.Should().Be("401 none | me: not called | subject= provider=local", because: "the whole answer was [{0}]", seen);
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

    // U+212A (KELVIN SIGN) lower-cases to an ASCII k, so the two addresses differ and fold to one.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OidcCallback_ShouldNotMatchTheAccount_WhenTheVerifiedAddressIsAnotherOne(bool accountWasJustRead)
    {
        using var factory = new Factory();
        var account = await factory.AddAccountAsync(UserRole.Admin);
        if (accountWasJustRead)
            await factory.Users.GetByEmailAsync(account.TenantId, Address, CancellationToken.None);

        await factory.SignInAsync("subject-1", "\u212Aate@linking.test", "true");

        (await factory.StoredAsync(account)).OidcSubject.Should().BeNull();
    }

    private sealed record Outcome(HttpStatusCode Status, string? Location);

    private sealed class Factory(bool policyRequiresMfa = false) : WebApplicationFactory<Program>
    {
        public const string TenantId = "oidc-linking-tenant";
        private const string Authority = "https://idp.linking.test";
        private const string ClientId = "verbara-console";

        private readonly TestIssuer _issuer = new(Authority, ClientId);
        private bool _autoCreate = true;

        public IUserStore Users => Services.GetRequiredService<IUserStore>();

        public async Task<User> AddAccountAsync(
            UserRole role, bool mfaEnabled = false, UserStatus status = UserStatus.Active, string? subject = null)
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
            return new Outcome(response.StatusCode, response.Headers.Location?.OriginalString);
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

        protected override void ConfigureWebHost(IWebHostBuilder builder) =>
            builder.ConfigureAppConfiguration(config => config.AddInMemoryCollection(
                new Dictionary<string, string?> { ["Platform:PublicBaseUrl"] = "https://console.linking.test" }));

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
            Task.FromResult(issuer.Answer(request.RequestUri!) is { } body
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}
