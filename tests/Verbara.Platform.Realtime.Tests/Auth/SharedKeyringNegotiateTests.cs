using System.Net;
using System.Security.Cryptography;
using Verbara.Platform.Identity.Auth.Jwt;
using Verbara.Platform.Identity.Redis;
using Verbara.Platform.Identity.Redis.Tests;
using Verbara.Platform.Realtime.Clients;
using Verbara.Platform.Realtime.Tests.Hosting;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace Verbara.Platform.Realtime.Tests.Auth;

/// <summary>
/// The shipped Realtime host on the identity Redis the Api writes, with no prefix configured on either side
/// (evaluation-stacks-share-the-identity-keyring, spec <c>identity-key-prefix</c>). The Api's side is the Api's own pool
/// writer: <see cref="JwtKeyRotationService"/> over a <see cref="RedisJwtKeyStore"/>, and a
/// <see cref="RedisJtiRevocationCache"/>, both with the Api's default <see cref="RedisIdentityOptions"/>. Realtime must
/// accept the tokens signed from that pool and see the revocations written there, and keep refusing at negotiate every
/// token whose key is not in the pool or whose signature was altered.
/// </summary>
/// <remarks>Needs Docker: the host's Postgres (<see cref="RealtimeHostFixture"/>) and the identity Redis.</remarks>
[Collection("Redis")]
public sealed class SharedKeyringNegotiateTests : IClassFixture<RealtimeHostFixture>
{
    private const string Tenant = "acme";
    private const int BurstSize = 10;
    private static readonly TimeSpan GuardTimeout = TimeSpan.FromSeconds(30);

    private readonly RealtimeHostFixture _host;
    private readonly RedisFixture _redis;

    public SharedKeyringNegotiateTests(RealtimeHostFixture host, RedisFixture redis)
    {
        _host = host;
        _redis = redis;
    }

    [Fact]
    public async Task Negotiate_ShouldAcceptTheApisTokenAndRefuseEveryForeignOrTamperedOne_WhenNeitherHostSetsAPrefix()
    {
        var apiKey = await ApiSigningKeyAsync(new RedisIdentityOptions());
        using var realtime = RealtimeOnTheApisRedis(prefix: null);
        using var client = realtime.CreateClient();
        using var timeout = new CancellationTokenSource(GuardTimeout);
        var expiresAt = DateTimeOffset.UtcNow.AddMinutes(15);

        var apiToken = RealtimeHostFixture.MintAccessToken(Tenant, NewUserId(), expiresAt, apiKey);
        (await NegotiateAsync(client, apiToken, timeout.Token)).Should().Be(HttpStatusCode.OK,
            because: "Realtime validates the Api's token with the key the Api wrote to the shared pool");

        var refused = new List<(string Kind, HttpStatusCode Status)>();
        for (var i = 0; i < BurstSize; i++)
        {
            // A key absent from the pool, under a key id the pool does not hold.
            var foreign = RealtimeHostFixture.MintAccessToken(Tenant, NewUserId(), expiresAt, ForeignKey(Guid.NewGuid().ToString("N")));
            refused.Add(("foreign key", await NegotiateAsync(client, foreign, timeout.Token)));

            // A key absent from the pool, claiming the pool key's id.
            var impostor = RealtimeHostFixture.MintAccessToken(Tenant, NewUserId(), expiresAt, ForeignKey(apiKey.Key.KeyId!));
            refused.Add(("foreign key under the pool's key id", await NegotiateAsync(client, impostor, timeout.Token)));

            // The pool's key, its signature altered after signing.
            var tampered = Tamper(RealtimeHostFixture.MintAccessToken(Tenant, NewUserId(), expiresAt, apiKey), i);
            refused.Add(("altered signature", await NegotiateAsync(client, tampered, timeout.Token)));
        }

        refused.Should().HaveCount(3 * BurstSize).And.OnlyContain(r => r.Status == HttpStatusCode.Unauthorized,
            because: "aligning the prefix widens nothing: a token not signed by a pool key is refused");
        (await NegotiateAsync(client, apiToken, timeout.Token)).Should().Be(HttpStatusCode.OK,
            because: "the burst does not lock out the Api's own token");
    }

    [Fact]
    public async Task HubConnect_ShouldBeRefused_WhenTheApiRevokedTheImpersonationToken()
    {
        var apiOptions = new RedisIdentityOptions();
        var apiKey = await ApiSigningKeyAsync(apiOptions);
        using var realtime = RealtimeOnTheApisRedis(prefix: null);
        _host.Status.Verdict = UserAccessVerdict.Allowed;
        var expiresAt = DateTimeOffset.UtcNow.AddMinutes(30);
        var revokedId = Guid.NewGuid().ToString();
        var revoked = RealtimeHostFixture.MintImpersonationToken(Tenant, NewUserId(), "platform", revokedId, expiresAt, apiKey);
        var live = RealtimeHostFixture.MintImpersonationToken(Tenant, NewUserId(), "platform", Guid.NewGuid().ToString(), expiresAt, apiKey);
        await new RedisJtiRevocationCache(_redis.Redis, Options.Create(apiOptions)).RevokeAsync(revokedId, expiresAt, CancellationToken.None);

        await using (var admitted = ConnectOverWebSockets(realtime, live))
        {
            await admitted.StartAsync();
            admitted.State.Should().Be(HubConnectionState.Connected,
                because: "an impersonation token the Api has not revoked connects, so a refusal below is the revocation's");
        }

        await using var connection = ConnectOverWebSockets(realtime, revoked);
        var act = () => connection.StartAsync();

        (await act.Should().ThrowAsync<HttpRequestException>(
                because: "Realtime sees the revocation the Api wrote under the shared default prefix"))
            .Which.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Negotiate_ShouldAcceptTheApisToken_WhenBothHostsSetTheSamePrefix()
    {
        const string Prefix = "tenant-lab:identity:";
        var apiKey = await ApiSigningKeyAsync(new RedisIdentityOptions { KeyPrefix = Prefix });
        using var realtime = RealtimeOnTheApisRedis(Prefix);
        using var client = realtime.CreateClient();
        using var timeout = new CancellationTokenSource(GuardTimeout);

        var apiToken = RealtimeHostFixture.MintAccessToken(Tenant, NewUserId(), DateTimeOffset.UtcNow.AddMinutes(15), apiKey);

        (await NegotiateAsync(client, apiToken, timeout.Token)).Should().Be(HttpStatusCode.OK);
    }

    /// <summary>
    /// The Api's active signing key, as the Api's rotation service puts it in the shared pool under
    /// <paramref name="apiOptions"/>' prefix (the Api's default unless the test sets one). The pool starts empty.
    /// </summary>
    private async Task<SigningCredentials> ApiSigningKeyAsync(RedisIdentityOptions apiOptions)
    {
        await _redis.FlushAsync();
        apiOptions.ConnectionString = _redis.ConnectionString;
        using var rotation = new JwtKeyRotationService(
            new RedisJwtKeyStore(_redis.Redis, Options.Create(apiOptions)),
            TimeProvider.System,
            Options.Create(new JwtKeyRotationOptions()));
        var entry = await rotation.GetActiveSigningKeyAsync();
        return new SigningCredentials(
            new SymmetricSecurityKey(Convert.FromBase64String(entry.Key)) { KeyId = entry.KeyId },
            SecurityAlgorithms.HmacSha256);
    }

    private WebApplicationFactory<Program> RealtimeOnTheApisRedis(string? prefix) =>
        _host.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:IdentityRedis", _redis.ConnectionString);
            if (prefix is not null)
                builder.UseSetting("Identity:Redis:KeyPrefix", prefix);
        });

    private static SigningCredentials ForeignKey(string keyId) => new(
        new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(64)) { KeyId = keyId },
        SecurityAlgorithms.HmacSha256);

    /// <summary>Flips one character of the signature segment (never the last, whose low bits base64url may drop).</summary>
    private static string Tamper(string token, int salt)
    {
        var signatureStart = token.LastIndexOf('.') + 1;
        var position = signatureStart + (salt % (token.Length - signatureStart - 1));
        var chars = token.ToCharArray();
        chars[position] = chars[position] == 'A' ? 'B' : 'A';
        return new string(chars);
    }

    private static HubConnection ConnectOverWebSockets(WebApplicationFactory<Program> realtime, string token)
    {
        var server = realtime.Server;
        return new HubConnectionBuilder()
            .WithUrl(new Uri(server.BaseAddress, "hubs/platform"), options =>
            {
                options.Transports = HttpTransportType.WebSockets;
                options.HttpMessageHandlerFactory = _ => server.CreateHandler();
                options.AccessTokenProvider = () => Task.FromResult<string?>(token);
                options.WebSocketFactory = async (context, cancellationToken) =>
                {
                    var client = server.CreateWebSocketClient();
                    client.ConfigureRequest = request => request.Headers.Authorization = $"Bearer {token}";
                    return await client.ConnectAsync(context.Uri, cancellationToken);
                };
            })
            .Build();
    }

    private static async Task<HttpStatusCode> NegotiateAsync(HttpClient client, string token, CancellationToken cancellationToken)
    {
        using var response = await client.PostAsync(
            new Uri($"/hubs/platform/negotiate?negotiateVersion=1&access_token={token}", UriKind.Relative), content: null, cancellationToken);
        return response.StatusCode;
    }

    private static string NewUserId() => $"keyring-user-{Guid.NewGuid():N}";
}
