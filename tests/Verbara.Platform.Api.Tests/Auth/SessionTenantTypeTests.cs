using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OtpNet;
using Verbara.Platform.Api.Endpoints;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Core;
using Verbara.Platform.Identity;
using Verbara.Platform.Identity.Mfa;
using Verbara.Sdk.Pro.MultiTenant;
using Xunit;

namespace Verbara.Platform.Api.Tests.Auth;

/// <summary>
/// openspec <c>tenants-read-their-own-audit</c>, task 1.4 (design D4, spec <c>session-tenant-type</c>): password
/// sign-in, MFA verify and refresh report the type of the caller's own tenant as <c>tenantType</c>, in lowercase, and
/// omit it for a tenant the store does not know; the API-key sign-in keeps its shape. Each case goes through the real
/// HTTP endpoint. The refresh burst is the wrong-input rule of <c>openspec/config.yaml</c> for the refresh path, which
/// had no endpoint-level burst test.
/// </summary>
public sealed class SessionTenantTypeTests : IClassFixture<AccountStatusApiFactory>
{
    private const string Password = "Session-Tenant-Type-Passw0rd!";
    private const string MfaSecret = "JBSWY3DPEHPK3PXP";
    private const int BurstSize = 12;

    private readonly AccountStatusApiFactory _factory;

    public SessionTenantTypeTests(AccountStatusApiFactory factory) => _factory = factory;

    [Theory]
    [InlineData(TenantType.Customer, "customer")]
    [InlineData(TenantType.Partner, "partner")]
    public async Task Login_ShouldReportTheTenantType_WhenUserSignsIn(TenantType type, string expected)
    {
        var user = NewUser(NewTenant(type));

        using var response = await LoginAsync(user);

        (await TenantTypeOfAsync(response)).Should().Be(expected);
    }

    [Fact]
    public async Task Login_ShouldReportPlatform_WhenHostUserSignsIn()
    {
        var user = NewUser(AccountStatusApiFactory.PlatformTenantId);

        using var response = await LoginAsync(user);

        (await TenantTypeOfAsync(response)).Should().Be("platform");
    }

    [Fact]
    public async Task Login_ShouldOmitTheTenantType_WhenTheStoreDoesNotKnowTheTenant()
    {
        var user = NewUser(NewId("sttt-unknown"));

        using var response = await LoginAsync(user);

        using var doc = await OkJsonAsync(response);
        doc.RootElement.TryGetProperty("accessToken", out _).Should().BeTrue();
        doc.RootElement.TryGetProperty("tenantType", out _).Should().BeFalse(
            because: "a tenant the store does not know has no type to report");
    }

    [Fact]
    public async Task MfaVerify_ShouldReportPlatform_WhenHostUserCompletesMfa()
    {
        var user = SeedMfaUser(AccountStatusApiFactory.PlatformTenantId);
        var challenge = await MintChallengeAsync(user);
        using var client = _factory.CreateClient();

        using var response = await client.PostAsJsonAsync("/api/v1/auth/mfa/verify", new
        {
            mfaToken = challenge,
            code = new Totp(Base32Encoding.ToBytes(MfaSecret)).ComputeTotp(DateTime.UtcNow),
        });

        (await TenantTypeOfAsync(response)).Should().Be("platform");
    }

    [Fact]
    public async Task Refresh_ShouldReportTheTenantType_WhenCustomerUserRefreshes()
    {
        var user = NewUser(NewTenant(TenantType.Customer));
        var (rawToken, _) = await _factory.Services.GetRequiredService<RefreshTokenService>()
            .GenerateAsync(user.UserId.Value, user.TenantId.Value, "10.0.0.1", "test", CancellationToken.None);
        using var client = _factory.CreateClient();

        using var response = await client.SendAsync(RefreshRequest(rawToken));

        (await TenantTypeOfAsync(response)).Should().Be("customer");
    }

    [Fact]
    public async Task ApiKeyLogin_ShouldKeepItsShape_WhenAUserBoundKeySignsIn()
    {
        var user = NewUser(NewTenant(TenantType.Customer));
        var rawKey = await SeedApiKeyAsync(user);
        using var client = _factory.CreateClient();

        using var response = await client.PostAsJsonAsync("/api/v1/auth/login/apikey", new { apiKey = rawKey });

        using var doc = await OkJsonAsync(response);
        doc.RootElement.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(["accessToken", "expiresAt"],
            because: "the API-key sign-in response keeps its shape");
    }

    [Fact]
    public async Task Refresh_ShouldRefuseEveryRequest_WhenABurstPresentsNeverIssuedTokens()
    {
        using var client = _factory.CreateClient();

        // Sequential: each request is awaited before the next one is sent.
        for (var attempt = 1; attempt <= BurstSize; attempt++)
        {
            using var response = await client.SendAsync(RefreshRequest(NewId($"never-issued-{attempt}")));
            await AssertRefusedWithoutTokenAsync(response, attempt);
        }
    }

    [Fact]
    public async Task Refresh_ShouldRefuseEveryRequest_WhenABurstReplaysAHardRevokedToken()
    {
        var user = NewUser(NewTenant(TenantType.Customer));
        string rawToken;
        string accessToken;
        using (var login = await LoginAsync(user))
        {
            login.StatusCode.Should().Be(HttpStatusCode.OK, await login.Content.ReadAsStringAsync());
            rawToken = RefreshCookieOf(login);
            using var doc = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
            accessToken = doc.RootElement.GetProperty("accessToken").GetString()!;
        }

        using (var logout = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/logout"))
        {
            logout.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            logout.Headers.Add("Cookie", $"{RefreshTokenCookie.Name}={rawToken}");
            using var client = _factory.CreateClient();
            using var loggedOut = await client.SendAsync(logout);
            ((int)loggedOut.StatusCode).Should().BeLessThan(300, because: "the logout revokes the refresh token");
        }

        using var burstClient = _factory.CreateClient();
        for (var attempt = 1; attempt <= BurstSize; attempt++)
        {
            using var response = await burstClient.SendAsync(RefreshRequest(rawToken));
            await AssertRefusedWithoutTokenAsync(response, attempt);
        }
    }

    // ─── Helpers ─────────────────────────────────────────────────────────────

    private static string NewId(string prefix) => $"{prefix}-{Guid.NewGuid().ToString("N")[..12]}";

    private string NewTenant(TenantType type)
    {
        var tenantId = NewId($"sttt-{type.ToString().ToLowerInvariant()}");
        using var scope = _factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<ITenantStore>().UpsertAsync(new Tenant
        {
            TenantId = tenantId,
            Name = tenantId,
            Status = TenantStatus.Active,
            Type = type,
            ParentTenantId = AccountStatusApiFactory.PlatformTenantId,
        }).AsTask().GetAwaiter().GetResult();
        return tenantId;
    }

    private User NewUser(string tenantId) =>
        _factory.SaveUser(NewId("sttt-user"), tenantId, UserRole.Agent, UserStatus.Active, Password);

    private User SeedMfaUser(string tenantId)
    {
        var userId = NewId("sttt-mfa-user");
        return _factory.SeedUser(new User
        {
            UserId = EntityId.From(userId),
            TenantId = new TenantId(tenantId),
            Email = $"{userId}@session-tenant-type.test",
            DisplayName = userId,
            Role = UserRole.Agent,
            Status = UserStatus.Active,
            CreatedAt = DateTimeOffset.UtcNow,
            MfaEnabled = true,
            MfaSecret = MfaSecret,
            MfaConfirmedAt = DateTimeOffset.UtcNow,
        });
    }

    private async Task<string> MintChallengeAsync(User user)
    {
        using var scope = _factory.Services.CreateScope();
        return await AuthEndpoints.GenerateMfaChallengeTokenAndStoreAsync(
            user.UserId.Value, user.TenantId.Value,
            scope.ServiceProvider.GetRequiredService<IMfaPendingCache>(), CancellationToken.None);
    }

    private async Task<string> SeedApiKeyAsync(User owner)
    {
        var rawKey = NewId("sttt-key");
        using var scope = _factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IApiKeyStore>().SaveAsync(new ApiKey
        {
            KeyId = EntityId.From(NewId("key")),
            TenantId = owner.TenantId,
            Name = "session-tenant-type-key",
            HashedKey = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(rawKey))),
            Scopes = ["*"],
            UserId = owner.UserId,
            KeyType = ApiKeyType.Standard,
            CreatedAt = DateTimeOffset.UtcNow,
        }, CancellationToken.None);
        return rawKey;
    }

    private async Task<HttpResponseMessage> LoginAsync(User user)
    {
        using var client = _factory.CreateClient();
        return await client.PostAsJsonAsync("/api/v1/auth/login",
            new { tenantId = user.TenantId.Value, email = user.Email, password = Password });
    }

    private static HttpRequestMessage RefreshRequest(string rawToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/refresh")
        {
            Content = JsonContent.Create(new { }),
        };
        request.Headers.Add("Cookie", $"{RefreshTokenCookie.Name}={rawToken}");
        return request;
    }

    private static string RefreshCookieOf(HttpResponseMessage response)
    {
        var prefix = RefreshTokenCookie.Name + "=";
        var cookie = response.Headers.GetValues("Set-Cookie").First(c => c.StartsWith(prefix, StringComparison.Ordinal));
        return cookie[prefix.Length..].Split(';')[0];
    }

    private static async Task<string?> TenantTypeOfAsync(HttpResponseMessage response)
    {
        using var doc = await OkJsonAsync(response);
        return doc.RootElement.TryGetProperty("tenantType", out var value) ? value.GetString() : null;
    }

    private static async Task<JsonDocument> OkJsonAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, because: text);
        return JsonDocument.Parse(text);
    }

    private static async Task AssertRefusedWithoutTokenAsync(HttpResponseMessage response, int attempt)
    {
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized, because: $"attempt {attempt} of the burst ({text})");
        text.Should().NotContain("tenantType").And.NotContain("accessToken");
    }
}
