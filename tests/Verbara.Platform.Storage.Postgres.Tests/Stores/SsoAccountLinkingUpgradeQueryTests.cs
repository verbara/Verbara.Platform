using System.Text.RegularExpressions;
using Npgsql;
using NpgsqlTypes;
using Verbara.Platform.Identity;
using Xunit.Abstractions;

namespace Verbara.Platform.Storage.Postgres.Tests.Stores;

/// <summary>
/// The query that <c>docs/operations/sso-account-linking.md</c> gives an operator to run before upgrading, read from
/// the page itself, so what runs here is what the page prints. It runs in a read-only transaction on the schema before
/// migration 041, where an operator runs it, and on the whole schema. Live-DB (Testcontainers): runs in CI's
/// "Live-DB Tests (Postgres)" job.
/// </summary>
[Trait("Category", "Integration")]
public sealed class SsoAccountLinkingUpgradeQueryTests(ConversationClockFixture fixture, ITestOutputHelper output)
    : IClassFixture<ConversationClockFixture>
{
    private const string Migration041 = "041_OidcTrustEmailWithoutVerifiedClaim.sql";

    [Theory]
    [InlineData(Migration041)]
    [InlineData(null)]
    public async Task PageQuery_ShouldCountTheAccountsOfEachTenantWithSingleSignOn_WhenRunBeforeAndAfterTheMigration(string? before)
    {
        var ds = await fixture.CreateDatabaseBeforeAsync(before);
        await TenantAsync(ds, "a-mixed", ssoEnabled: true);
        await UserAsync(ds, "a-mixed", "confirmed", "s-1", emailVerified: true);
        await UserAsync(ds, "a-mixed", "unconfirmed", "s-2", emailVerified: false);
        await UserAsync(ds, "a-mixed", "suspended-linked", "s-3", emailVerified: false, UserStatus.Suspended);
        await UserAsync(ds, "a-mixed", "waiting", subject: null, emailVerified: false);
        await UserAsync(ds, "a-mixed", "waiting-confirmed", subject: null, emailVerified: true);
        await UserAsync(ds, "a-mixed", "suspended", subject: null, emailVerified: false, UserStatus.Suspended);
        await UserAsync(ds, "a-mixed", "deactivated", subject: null, emailVerified: false, UserStatus.Deactivated);
        await TenantAsync(ds, "b-empty", ssoEnabled: true);
        await TenantAsync(ds, "c-without-sso", ssoEnabled: false);
        await UserAsync(ds, "c-without-sso", "waiting", subject: null, emailVerified: false);

        (await RunAsync(ds)).Should().Equal(
            "a-mixed | https://a-mixed.idp.example | 3 | 1 | 2",
            "b-empty | https://b-empty.idp.example | 0 | 0 | 0");
    }

    private async Task<List<string>> RunAsync(NpgsqlDataSource ds)
    {
        await using var connection = await ds.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SET TRANSACTION READ ONLY";
        await command.ExecuteNonQueryAsync();

        command.CommandText = SsoAccountLinkingPage.Query();
        await using var reader = await command.ExecuteReaderAsync();
        Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).Should().Equal(SsoAccountLinkingPage.Columns);
        var rows = new List<string>();
        while (await reader.ReadAsync())
        {
            rows.Add($"{reader.GetString(0)} | {reader.GetString(1)} | {reader.GetInt64(2)} | " +
                $"{reader.GetInt64(3)} | {reader.GetInt64(4)}");
        }

        output.WriteLine(string.Join(" | ", SsoAccountLinkingPage.Columns));
        rows.ForEach(output.WriteLine);
        return rows;
    }

    private static Task TenantAsync(NpgsqlDataSource ds, string tenantId, bool ssoEnabled) =>
        ConversationClockFixture.ExecuteAsync(
            ds,
            "INSERT INTO tenant_auth_config (tenant_id, oidc_enabled, oidc_authority) VALUES (@TenantId, @Enabled, @Authority)",
            new NpgsqlParameter("TenantId", tenantId),
            new NpgsqlParameter("Enabled", ssoEnabled),
            new NpgsqlParameter("Authority", $"https://{tenantId}.idp.example"));

    private static Task UserAsync(
        NpgsqlDataSource ds, string tenantId, string userId, string? subject, bool emailVerified,
        UserStatus status = UserStatus.Active) =>
        ConversationClockFixture.ExecuteAsync(
            ds,
            "INSERT INTO users (user_id, tenant_id, email, display_name, role, status, email_verified, oidc_subject, created_at) " +
            "VALUES (@UserId, @TenantId, @Email, @UserId, @Role, @Status, @EmailVerified, @Subject, now())",
            new NpgsqlParameter("UserId", userId),
            new NpgsqlParameter("TenantId", tenantId),
            new NpgsqlParameter("Email", $"{userId}@example.com"),
            new NpgsqlParameter("Role", NpgsqlDbType.Integer) { Value = (int)UserRole.Agent },
            new NpgsqlParameter("Status", (int)status),
            new NpgsqlParameter("EmailVerified", emailVerified),
            new NpgsqlParameter("Subject", NpgsqlDbType.Text) { Value = (object?)subject ?? DBNull.Value });
}

/// <summary>What the operator's page prints; no database needed.</summary>
public sealed class SsoAccountLinkingPageTests
{
    [Fact]
    public void Page_ShouldPrintOneReadOnlyQueryAndExplainItsColumns_WhenRead()
    {
        SsoAccountLinkingPage.Query().Should().StartWith("SELECT ").And.EndWith(";");

        var page = SsoAccountLinkingPage.Text();
        SsoAccountLinkingPage.Columns.Should().AllSatisfy(column => page.Should().Contain($"| `{column}` |"));
    }
}

/// <summary><c>docs/operations/sso-account-linking.md</c>, as the repository has it.</summary>
internal static partial class SsoAccountLinkingPage
{
    public static readonly string[] Columns =
        ["tenant_id", "oidc_authority", "linked", "linked_confirmed", "not_linked_yet"];

    public static string Text() =>
        File.ReadAllText(RepositoryFile(Path.Join("docs", "operations", "sso-account-linking.md"))).ReplaceLineEndings("\n");

    /// <summary>The page's only SQL block.</summary>
    public static string Query()
    {
        var blocks = SqlBlock().Matches(Text());
        blocks.Should().ContainSingle("the page gives the operator one query");
        return blocks[0].Groups[1].Value;
    }

    [GeneratedRegex("^```sql\n(.*?)\n```$", RegexOptions.Multiline | RegexOptions.Singleline, matchTimeoutMilliseconds: 1000)]
    private static partial Regex SqlBlock();

    private static string RepositoryFile(string name)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Join(directory.FullName, name);
            if (File.Exists(candidate))
                return candidate;
        }

        throw new FileNotFoundException($"No {name} above {AppContext.BaseDirectory}.");
    }
}
