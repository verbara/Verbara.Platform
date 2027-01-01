using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Verbara.Platform.Core;
using Verbara.Platform.Identity;
using Verbara.Platform.Identity.OidcTokenExchange;
using Verbara.Platform.Storage.Postgres.Stores;
using Xunit.Abstractions;

namespace Verbara.Platform.Storage.Postgres.Tests.Stores;

/// <summary>
/// When a single sign-on links the account that holds the token's address: <see cref="OidcUserProvisioningService"/>
/// over <see cref="PostgresUserStore"/> with no cache, on the real embedded migrations and the image pinned by
/// <see cref="PinnedPostgres18MigrationsFixture"/>. An account is linked through a verified address that equals its
/// own, ignoring the case of the letters A to Z only; a missing claim is enough when the tenant's stored setting says so.
/// Every sign-in uses the settings read back from <see cref="PostgresTenantAuthConfigStore"/>. Each test uses a tenant
/// of its own and writes the server version and the tenant's stored rows to the test output.
/// </summary>
[Trait("Category", "Integration")]
public sealed class OidcAccountLinkingLiveDbTests : IClassFixture<PinnedPostgres18MigrationsFixture>
{
    private const string Address = "kate@example.com";

    /// <summary><see cref="Address"/> with U+212A (KELVIN SIGN) in place of the letter k.</summary>
    private const string AddressWithKelvinSign = "\u212Aate@example.com";

    private static readonly CancellationToken None = CancellationToken.None;

    private readonly PinnedPostgres18MigrationsFixture _fixture;
    private readonly ITestOutputHelper _output;
    private readonly PostgresUserStore _users;
    private readonly PostgresTenantAuthConfigStore _configs;
    private readonly TenantId _tenant = new($"t-{Guid.NewGuid():N}");
    private readonly string _subject = $"subject-{Guid.NewGuid():N}";

    public OidcAccountLinkingLiveDbTests(PinnedPostgres18MigrationsFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
        var dataProtection = new EphemeralDataProtectionProvider();
        _users = new PostgresUserStore(fixture.DataSource, dataProtection);
        _configs = new PostgresTenantAuthConfigStore(fixture.DataSource, dataProtection);
    }

    [Fact]
    public async Task ProvisionOrUpdateAsync_ShouldLeaveTheAccountUnlinked_WhenTheEmailIsNotVerified()
    {
        var account = await AddAccountAsync();

        await ProvisionAsync(Address, OidcEmailVerification.NotVerified);

        await ShouldBeUnlinkedAsync(account);
    }

    // Only the account is asserted: whether the look-up finds it for this address depends on the server's lower(),
    // which the output shows, and the rule is the same in both cases.
    [Fact]
    public async Task ProvisionOrUpdateAsync_ShouldLeaveTheAccountUnlinked_WhenTheVerifiedEmailDiffersInALetterOutsideAToZ()
    {
        var account = await AddAccountAsync();

        await ProvisionAsync(AddressWithKelvinSign, OidcEmailVerification.Verified);

        await ShouldBeUnlinkedAsync(account);
    }

    [Fact]
    public async Task ProvisionOrUpdateAsync_ShouldLinkTheAccount_WhenTheVerifiedEmailIsItsOwn()
    {
        var account = await AddAccountAsync();

        var result = await ProvisionAsync(Address, OidcEmailVerification.Verified);

        result!.UserId.Should().Be(account.UserId);
        var stored = await StoredAsync(account);
        (stored.OidcSubject, stored.AuthProvider, stored.EmailVerified).Should().Be((_subject, "oidc", true));
        (await _users.ListAsync(_tenant, new PagedQuery(), None)).TotalCount.Should().Be(1);
    }

    [Fact]
    public async Task ProvisionOrUpdateAsync_ShouldLinkTheAccountAndLeaveItsFlagDown_WhenTheClaimIsMissingAndTheStoredSettingIsOn()
    {
        var account = await AddAccountAsync();

        var result = await ProvisionAsync(Address, OidcEmailVerification.Missing, trustWithoutClaim: true);

        result!.UserId.Should().Be(account.UserId);
        var stored = await StoredAsync(account);
        (stored.OidcSubject, stored.AuthProvider, stored.EmailVerified).Should().Be((_subject, "oidc", false));
    }

    [Theory]
    [InlineData(OidcEmailVerification.Missing, false)]
    [InlineData(OidcEmailVerification.NotVerified, true)]
    public async Task ProvisionOrUpdateAsync_ShouldLeaveTheAccountUnlinked_WhenTheStoredSettingDoesNotExcuseTheClaim(
        OidcEmailVerification claim, bool trustWithoutClaim)
    {
        var account = await AddAccountAsync();

        var result = await ProvisionAsync(Address, claim, trustWithoutClaim);

        result.Should().BeNull();
        await ShouldBeUnlinkedAsync(account);
    }

    [Fact]
    public async Task ProvisionOrUpdateAsync_ShouldCreateAUserAndLinkNothing_WhenNoAccountHoldsTheVerifiedEmail()
    {
        var account = await AddAccountAsync();

        var result = await ProvisionAsync("nobody@example.com", OidcEmailVerification.Verified);

        result!.UserId.Should().NotBe(account.UserId);
        var created = await StoredAsync(result);
        (created.Email, created.OidcSubject, created.AuthProvider, created.EmailVerified)
            .Should().Be(("nobody@example.com", _subject, "oidc", true));
        await ShouldBeUnlinkedAsync(account);
    }

    private async Task ShouldBeUnlinkedAsync(User account)
    {
        var stored = await StoredAsync(account);
        stored.OidcSubject.Should().BeNull();
        (stored.AuthProvider, stored.EmailVerified).Should().Be(("local", false));
    }

    private async Task<User> StoredAsync(User user) => (await _users.GetByIdAsync(_tenant, user.UserId, None))!;

    private async Task<User> AddAccountAsync()
    {
        var account = new User
        {
            UserId = EntityId.New(),
            TenantId = _tenant,
            Email = Address,
            DisplayName = "Kate",
            Role = UserRole.Agent,
            Status = UserStatus.Active,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        await _users.CreateAsync(account, None);
        return account;
    }

    /// <summary>One sign-in of this test's subject, followed by the stored rows in the test output.</summary>
    private async Task<User?> ProvisionAsync(string email, OidcEmailVerification emailVerified, bool trustWithoutClaim = false)
    {
        var dataSource = _fixture.DataSource;
        var service = new OidcUserProvisioningService(
            _users, new PostgresTenantRoleStore(dataSource), new PostgresRoleTemplateStore(dataSource),
            new PostgresUserRoleStore(dataSource), NullLogger<OidcUserProvisioningService>.Instance);

        await _configs.SaveAsync(
            new TenantAuthConfig
            {
                TenantId = _tenant.Value,
                OidcEnabled = true,
                OidcAutoCreateUsers = true,
                OidcTrustEmailWithoutVerifiedClaim = trustWithoutClaim,
            },
            None);
        var config = (await _configs.GetAsync(_tenant.Value, None))!;

        await WriteServerAsync(email);
        await WriteRowsAsync("before");
        var result = (await service.ProvisionOrUpdateAsync(
            _tenant.Value,
            new OidcClaimsResult(_subject, email, null, emailVerified) { EmailIsOneText = true },
            config,
            None)).User;
        _output.WriteLine($"sign-in: subject={_subject} email={Escaped(email)} email_verified={emailVerified} setting={config.OidcTrustEmailWithoutVerifiedClaim} -> user {result?.UserId.Value ?? "none"}");
        await WriteRowsAsync("after");
        return result;
    }

    private async Task WriteServerAsync(string email)
    {
        await using var command = _fixture.DataSource.CreateCommand("SELECT version(), lower(@Email) = lower(@Address)");
        command.Parameters.Add(new NpgsqlParameter<string>("Email", email));
        command.Parameters.Add(new NpgsqlParameter<string>("Address", Address));
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        _output.WriteLine($"server: {reader.GetString(0)}");
        _output.WriteLine($"image: {PinnedPostgres18MigrationsFixture.Image}");
        _output.WriteLine($"lower({Escaped(email)}) = lower({Address}): {reader.GetBoolean(1)}");
    }

    private async Task WriteRowsAsync(string moment)
    {
        await using var command = _fixture.DataSource.CreateCommand(
            "SELECT user_id, email, auth_provider, oidc_subject, email_verified FROM users " +
            "WHERE tenant_id = @TenantId ORDER BY created_at, user_id");
        command.Parameters.Add(new NpgsqlParameter<string>("TenantId", _tenant.Value));
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var subject = await reader.IsDBNullAsync(3) ? "NULL" : reader.GetString(3);
            _output.WriteLine(
                $"row {moment}: user_id={reader.GetString(0)} email={Escaped(reader.GetString(1))} " +
                $"auth_provider={reader.GetString(2)} oidc_subject={subject} email_verified={reader.GetBoolean(4)}");
        }
    }

    /// <summary>The text with U+212A written as an escape, because it prints like the letter K.</summary>
    private static string Escaped(string text) => text.Replace("\u212A", "\\u212A", StringComparison.Ordinal);
}
