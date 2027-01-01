using FluentAssertions.Execution;
using Npgsql;
using Verbara.Platform.Storage.Postgres.Seeds;
using Verbara.Platform.Storage.Postgres.Stores;
using Verbara.Platform.Storage.Postgres.Tests.Stores;
using Verbara.Sdk.Data.Npgsql;
using Verbara.Sdk.Pro.MultiTenant;
using static Verbara.Platform.Storage.Postgres.Seeds.RoleTemplateSeeder;

namespace Verbara.Platform.Storage.Postgres.Tests.Seeds;

/// <summary>
/// rbac-reseed-reaches-every-platform-admin: which roles and tenants the reseed covers, that it only adds, what it
/// reports, the preview, and that one tenant's failure does not stop the others. On the pinned PostgreSQL 18 with the real
/// migrations, catalog and templates; the class shares one database, so each test asserts on its own tenant ids only.
/// </summary>
[Trait("Category", "Integration")]
public sealed class RoleTemplateSeederReseedCoverageTests(PinnedPostgres18MigrationsFixture fixture)
    : IClassFixture<PinnedPostgres18MigrationsFixture>, IAsyncLifetime
{
    private const string TemplateId = "platform_admin";
    private const string TemplateName = "Platform Admin";

    /// <summary>Two permissions of the template that the roles under test are created without.</summary>
    private static readonly string[] s_missing = ["platform:tenant:impersonate", "system:audit:export"];

    private static readonly string[] s_template = [.. RoleTemplateSeeder.GetTemplatePermissions(TemplateId)];

    private static readonly string[] s_outdated = [.. s_template.Except(s_missing)];

    public async Task InitializeAsync()
    {
        await PermissionSeeder.SeedAsync(fixture.DataSource);
        await RoleTemplateSeeder.SeedAsync(fixture.DataSource);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    // ------------------------------------------------------------------ 1.2 role ids

    [Theory]
    [InlineData("platform-admin-{0}")]
    [InlineData("role_platform_admin_{0}")]
    [InlineData("platform_admin")]
    public async Task ReseedExistingTenantsAsync_ShouldAddTheMissingPermissions_WhenTheRoleHasACoveredId(string roleIdFormat)
    {
        var tenant = NewTenantId();
        var roleId = roleIdFormat.Replace("{0}", tenant, StringComparison.Ordinal);
        await CreateRoleAsync(tenant, roleId, TemplateName, TemplateId, s_outdated);

        await ReseedAsync(tenant);

        s_missing.Intersect(await ReadPermissionsAsync(tenant, roleId)).Should().BeEquivalentTo(s_missing);
    }

    [Fact]
    public async Task ReseedExistingTenantsAsync_ShouldNotChangeTheRole_WhenItWasRenamed()
    {
        var tenant = NewTenantId();
        var roleId = $"role_platform_admin_{tenant}";
        await CreateRoleAsync(tenant, roleId, "Support desk", TemplateId, s_outdated);

        await ReseedAsync(tenant);

        (await ReadPermissionsAsync(tenant, roleId)).Should().BeEquivalentTo(s_outdated);
    }

    [Fact]
    public async Task ReseedExistingTenantsAsync_ShouldNotChangeTheRole_WhenItsIdIsGenerated()
    {
        var tenant = NewTenantId();
        var roleId = Guid.NewGuid().ToString("N")[..12];
        await CreateRoleAsync(tenant, roleId, TemplateName, TemplateId, s_outdated);

        await ReseedAsync(tenant);

        (await ReadPermissionsAsync(tenant, roleId)).Should().BeEquivalentTo(s_outdated);
    }

    [Theory]
    [InlineData(TemplateName)]
    [InlineData("Admin")] // that other template's own name, so only the source tells the role apart
    public async Task ReseedExistingTenantsAsync_ShouldNotChangeTheRole_WhenItComesFromAnotherTemplate(string name)
    {
        var tenant = NewTenantId();
        var roleId = $"role_platform_admin_{tenant}";
        await CreateRoleAsync(tenant, roleId, name, "admin", s_outdated);

        await ReseedAsync(tenant);

        (await ReadPermissionsAsync(tenant, roleId)).Should().BeEquivalentTo(s_outdated);
    }

    [Fact]
    public async Task ReseedExistingTenantsAsync_ShouldNotChangeTheRole_WhenItsTenantWasNotAskedFor()
    {
        var asked = NewTenantId();
        var other = NewTenantId();
        await CreateRoleAsync(asked, TemplateId, TemplateName, TemplateId, s_outdated);
        await CreateRoleAsync(other, TemplateId, TemplateName, TemplateId, s_outdated);

        await ReseedAsync(asked);

        (await ReadPermissionsAsync(other, TemplateId)).Should().BeEquivalentTo(s_outdated);
    }

    // ------------------------------------------------------------------ 1.3 nothing is removed

    [Fact]
    public async Task ReseedExistingTenantsAsync_ShouldKeepTheCreditGrantPermission_WhenTheRoleHoldsTheWholeTemplate()
    {
        var tenant = NewTenantId();
        await CreateRoleAsync(tenant, TemplateId, TemplateName, TemplateId, s_template);

        await ReseedAsync(tenant);

        var stored = await ReadPermissionsAsync(tenant, TemplateId);
        s_template.Should().Contain("billing:credits:grant");
        s_template.Except(stored).Should().BeEmpty("the reseed removes no permission");
    }

    [Fact]
    public async Task ReseedExistingTenantsAsync_ShouldKeepAnExtraPermission_WhenTheTemplateDoesNotHoldIt()
    {
        var tenant = NewTenantId();
        var extra = $"test:extra:{Guid.NewGuid():N}";
        await fixture.DataSource.ExecuteAsync(
            "INSERT INTO permissions (permission_id, category, resource, action, description, implies) " +
            "VALUES (@Id, 'test', 'extra', 'extra', 'catalogued, outside the template', ARRAY[]::text[])",
            p => p.Add(new NpgsqlParameter("Id", extra)),
            CancellationToken.None);
        await CreateRoleAsync(tenant, TemplateId, TemplateName, TemplateId, [.. s_template, extra]);

        await ReseedAsync(tenant);

        var stored = await ReadPermissionsAsync(tenant, TemplateId);
        stored.Where(id => id == extra).Should().ContainSingle("the reseed removes no permission");
    }

    // ------------------------------------------------------------------ 1.4 tenants

    [Theory]
    [InlineData(TenantStatus.Active, true)]
    [InlineData(TenantStatus.Warning, true)]
    [InlineData(TenantStatus.Degraded, true)]
    [InlineData(TenantStatus.Suspended, true)]
    [InlineData(TenantStatus.PendingDeletion, true)]
    [InlineData(TenantStatus.Deleted, false)]
    public async Task ListTenantsToReseedAsync_ShouldListTheTenantUnlessItIsDeleted_WhenItIsAtAStatus(TenantStatus status, bool covered)
    {
        var tenant = NewTenantId();
        await CreateTenantAsync(tenant, status);

        await using var conn = await fixture.DataSource.OpenConnectionAsync();
        var listed = await RoleTemplateSeeder.ListTenantsToReseedAsync(conn);

        listed.Where(id => id == tenant).Should().HaveCount(covered ? 1 : 0);
    }

    // ------------------------------------------------------------------ 1.5 one tenant fails

    [Fact]
    public async Task ReseedExistingTenantsAsync_ShouldProcessTheOtherTenants_WhenOneTenantFails()
    {
        var first = NewTenantId();
        var second = NewTenantId();
        var third = NewTenantId();
        foreach (var tenant in new[] { first, second, third })
        {
            await CreateRoleAsync(tenant, TemplateId, TemplateName, TemplateId, s_outdated);
        }

        await WithInsertTriggerAsync(second, "RAISE EXCEPTION 'insert refused by the test trigger';", async () =>
        {
            ReseedReport? report = null;
            var act = async () => report = await ReseedAsync(first, second, third);

            using var scope = new AssertionScope();
            await act.Should().NotThrowAsync();
            s_missing.Intersect(await ReadPermissionsAsync(first, TemplateId)).Should().BeEquivalentTo(s_missing, "the first tenant is updated");
            (await ReadPermissionsAsync(second, TemplateId)).Should().BeEquivalentTo(s_outdated, "the second tenant is unchanged");
            s_missing.Intersect(await ReadPermissionsAsync(third, TemplateId)).Should().BeEquivalentTo(s_missing, "the third tenant is updated");
            report?.Succeeded.Should().BeFalse();
            report?.Results.Select(r => (r.TenantId, r.Outcome)).Should().Equal(
                (first, ReseedOutcome.Changed), (second, ReseedOutcome.Failed), (third, ReseedOutcome.Changed));
            report?.Results[1].Error.Should().Contain("insert refused by the test trigger");
            return report;
        });
    }

    // ------------------------------------------------------------------ 2.2 the report

    [Fact]
    public async Task ReseedExistingTenantsAsync_ShouldReportTheRoleAligned_WhenItRunsASecondTime()
    {
        var tenant = NewTenantId();
        var roleId = $"platform-admin-{tenant}";
        await CreateRoleAsync(tenant, roleId, "platform ADMIN", TemplateId, s_outdated); // the case of the name is ignored

        var first = await ReseedAsync(tenant);
        var second = await ReseedAsync(tenant);

        first.Results.Should().BeEquivalentTo(
            [new ReseedResult(tenant, ReseedOutcome.Changed, new ReseedRole(roleId, "platform ADMIN", 0), s_missing)]);
        second.Results.Should().BeEquivalentTo(
            [new ReseedResult(tenant, ReseedOutcome.Aligned, new ReseedRole(roleId, "platform ADMIN", 0), [])]);
        second.Succeeded.Should().BeTrue();
        (await ReadPermissionsAsync(tenant, roleId)).Should().BeEquivalentTo(s_template);
    }

    [Fact]
    public async Task ReseedExistingTenantsAsync_ShouldListTheRoleAsSkippedWithWhatItLacks_WhenItIsNotTheProductsCopy()
    {
        var renamed = NewTenantId();
        var custom = NewTenantId();
        await CreateRoleAsync(renamed, $"role_platform_admin_{renamed}", "Support desk", TemplateId, s_outdated);
        await CreateRoleAsync(custom, "0a1b2c3d4e5f", TemplateName, TemplateId, s_outdated);

        var report = await ReseedAsync(renamed, custom);

        report.Results.Should().BeEquivalentTo(
        [
            new ReseedResult(renamed, ReseedOutcome.Skipped, new ReseedRole($"role_platform_admin_{renamed}", "Support desk", 0), s_missing),
            new ReseedResult(custom, ReseedOutcome.Skipped, new ReseedRole("0a1b2c3d4e5f", TemplateName, 0), s_missing),
        ]);
        report.Succeeded.Should().BeTrue();
    }

    [Fact]
    public async Task ReseedExistingTenantsAsync_ShouldReportEveryRole_WhenATenantHasSeveralMadeFromTheTemplate()
    {
        var tenant = NewTenantId();
        await CreateRoleAsync(tenant, $"role_platform_admin_{tenant}", TemplateName, TemplateId, s_outdated);
        await CreateRoleAsync(tenant, "0a1b2c3d4e5f", "Support desk", TemplateId, s_outdated);

        var report = await ReseedAsync(tenant);

        report.Results.Select(r => (r.Role?.RoleId, r.Outcome)).Should().BeEquivalentTo(
        [
            ((string?)$"role_platform_admin_{tenant}", ReseedOutcome.Changed),
            ((string?)"0a1b2c3d4e5f", ReseedOutcome.Skipped),
        ]);
    }

    [Fact]
    public async Task ReseedExistingTenantsAsync_ShouldReportTheTenant_WhenItHasNoRoleToChange()
    {
        var without = NewTenantId();
        var deleted = NewTenantId();
        var unknown = NewTenantId();
        await CreateTenantAsync(without, TenantStatus.Active);
        await CreateTenantAsync(deleted, TenantStatus.Deleted);
        await CreateRoleAsync(deleted, TemplateId, TemplateName, TemplateId, s_outdated);

        var report = await ReseedAsync(without, deleted, unknown);

        report.Results.Should().BeEquivalentTo(
        [
            new ReseedResult(without, ReseedOutcome.NoPlatformAdminRole, null, []),
            new ReseedResult(deleted, ReseedOutcome.Skipped, null, []),
            new ReseedResult(unknown, ReseedOutcome.NotFound, null, []),
        ]);
        report.Succeeded.Should().BeFalse("a named tenant does not exist");
        (await ReadPermissionsAsync(deleted, TemplateId)).Should().BeEquivalentTo(s_outdated);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReseedExistingTenantsAsync_ShouldRefuse_WhenTheStoredTemplateLacksAPermissionOfThisVersion(bool apply)
    {
        var tenant = NewTenantId();
        await CreateRoleAsync(tenant, TemplateId, TemplateName, TemplateId, s_outdated);
        await ExecuteAsync(
            "DELETE FROM role_template_permissions WHERE template_id = 'platform_admin' AND permission_id = 'system:audit:export'");
        try
        {
            await using var conn = await fixture.DataSource.OpenConnectionAsync();
            var report = await ReseedExistingTenantsAsync([tenant], conn, apply);

            report.Refusal.Should().Contain("system:audit:export").And.Contain("Start the new version of the platform first");
            report.Succeeded.Should().BeFalse();
            report.Results.Should().BeEmpty();
            (await ReadPermissionsAsync(tenant, TemplateId)).Should().BeEquivalentTo(s_outdated);
        }
        finally
        {
            await RoleTemplateSeeder.SeedAsync(fixture.DataSource);
        }
    }

    [Fact]
    public async Task ReseedExistingTenantsAsync_ShouldProcessTheNextTenant_WhenAFailureClosesTheConnection()
    {
        var first = NewTenantId();
        var second = NewTenantId();
        await CreateRoleAsync(first, TemplateId, TemplateName, TemplateId, s_outdated);
        await CreateRoleAsync(second, TemplateId, TemplateName, TemplateId, s_outdated);

        var report = await WithInsertTriggerAsync(
            first, "PERFORM pg_terminate_backend(pg_backend_pid()); RETURN NEW;", () => ReseedAsync(first, second));

        report.Results.Select(r => (r.TenantId, r.Outcome)).Should().Equal(
            (first, ReseedOutcome.Failed), (second, ReseedOutcome.Changed));
        (await ReadPermissionsAsync(first, TemplateId)).Should().BeEquivalentTo(s_outdated);
        (await ReadPermissionsAsync(second, TemplateId)).Should().BeEquivalentTo(s_template);
    }

    [Fact]
    public async Task ReseedExistingTenantsAsync_ShouldEndTheRun_WhenItIsCancelled()
    {
        var tenant = NewTenantId();
        await CreateRoleAsync(tenant, TemplateId, TemplateName, TemplateId, s_outdated);
        using var cts = new CancellationTokenSource();
        await using var conn = await fixture.DataSource.OpenConnectionAsync();

        var act = () => ReseedExistingTenantsAsync(CancelThenYield(cts, tenant), conn, apply: true, ct: cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        (await ReadPermissionsAsync(tenant, TemplateId)).Should().BeEquivalentTo(s_outdated);
    }

    [Fact]
    public async Task ReseedExistingTenantsAsync_ShouldEndTheRun_WhenItIsCancelledWhileATenantIsWritten()
    {
        var tenant = NewTenantId();
        await CreateRoleAsync(tenant, TemplateId, TemplateName, TemplateId, s_outdated);
        using var cts = new CancellationTokenSource();
        await using var conn = await fixture.DataSource.OpenConnectionAsync();
        // The notice says that the insert has begun; a timer thread cancels, not the one that reads the answer.
        conn.Notice += (_, _) => cts.CancelAfter(TimeSpan.Zero);

        var act = () => WithInsertTriggerAsync(
            tenant,
            "RAISE NOTICE 'inserting'; PERFORM pg_sleep(10); RETURN NEW;",
            () => ReseedExistingTenantsAsync([tenant], conn, apply: true, ct: cts.Token));

        await act.Should().ThrowAsync<OperationCanceledException>();
        (await ReadPermissionsAsync(tenant, TemplateId)).Should().BeEquivalentTo(s_outdated);
    }

    [Fact]
    public async Task ReseedExistingTenantsAsync_ShouldFinishAndReportTheTenantAndThenEndTheRun_WhenItIsCancelledDuringTheCommit()
    {
        var tenant = NewTenantId();
        var next = NewTenantId();
        await CreateRoleAsync(tenant, TemplateId, TemplateName, TemplateId, s_outdated);
        await CreateRoleAsync(next, TemplateId, TemplateName, TemplateId, s_outdated);
        using var cts = new CancellationTokenSource();
        await using var conn = await fixture.DataSource.OpenConnectionAsync();
        // The notice says that the commit has begun. The sleep only gives a cancellable commit the time to be cut short.
        conn.Notice += (_, _) => cts.CancelAfter(TimeSpan.Zero);
        var reported = new List<ReseedResult>();

        var act = () => WithInsertTriggerAsync(
            tenant,
            "RAISE NOTICE 'committing'; PERFORM pg_sleep(2); RETURN NULL;",
            () => ReseedExistingTenantsAsync([tenant, next], conn, apply: true, onTenantDone: reported.AddRange, ct: cts.Token),
            atCommit: true);

        await act.Should().ThrowAsync<OperationCanceledException>();
        reported.Select(r => (r.TenantId, r.Outcome)).Should().Equal((tenant, ReseedOutcome.Changed));
        reported[0].Permissions.Should().BeEquivalentTo(s_missing);
        (await ReadPermissionsAsync(tenant, TemplateId)).Should().BeEquivalentTo(s_template);
        (await ReadPermissionsAsync(next, TemplateId)).Should().BeEquivalentTo(s_outdated);
    }

    [Theory]
    [InlineData("PERFORM pg_terminate_backend(pg_backend_pid()); RETURN NULL;", true)]
    [InlineData("RAISE EXCEPTION 'commit refused by the test trigger';", false)]
    public async Task ReseedExistingTenantsAsync_ShouldListTheRowsOnlyIfTheServerDidNotAnswer_WhenTheCommitFails(
        string atCommit, bool unconfirmed)
    {
        var tenant = NewTenantId();
        var next = NewTenantId();
        await CreateRoleAsync(tenant, TemplateId, TemplateName, TemplateId, s_outdated);
        await CreateRoleAsync(next, TemplateId, TemplateName, TemplateId, s_outdated);

        var report = await WithInsertTriggerAsync(tenant, atCommit, () => ReseedAsync(tenant, next), atCommit: true);

        report.Succeeded.Should().BeFalse();
        report.Results.Select(r => (r.TenantId, r.Outcome)).Should().Equal(
            (tenant, ReseedOutcome.Failed), (next, ReseedOutcome.Changed));
        report.Results[0].Error.Should().NotBeNullOrEmpty();
        (report.Results[0].Role?.RoleId).Should().Be(unconfirmed ? TemplateId : null);
        report.Results[0].Permissions.Should().BeEquivalentTo(unconfirmed ? s_missing : []);
    }

    // ------------------------------------------------------------------ 2.3 the preview and the permissions considered

    [Fact]
    public async Task ReseedExistingTenantsAsync_ShouldWriteNothingAndListWhatApplyAdds_WhenItIsAPreview()
    {
        var tenant = NewTenantId();
        var roleId = $"role_platform_admin_{tenant}";
        await CreateRoleAsync(tenant, roleId, TemplateName, TemplateId, s_outdated);
        await CreateRoleAsync(tenant, "0a1b2c3d4e5f", "Support desk", TemplateId, s_outdated);
        await AddHoldersAsync(tenant, roleId, 3);

        await using var conn = await fixture.DataSource.OpenConnectionAsync();
        var preview = await ReseedExistingTenantsAsync([tenant], conn);
        var afterPreview = await ReadPermissionsAsync(tenant, roleId);
        var applied = await ReseedAsync(tenant);

        afterPreview.Should().BeEquivalentTo(s_outdated, "a preview writes nothing");
        preview.Results.Should().ContainEquivalentOf(
            new ReseedResult(tenant, ReseedOutcome.Changed, new ReseedRole(roleId, TemplateName, 3), s_missing));
        applied.Results.Should().BeEquivalentTo(preview.Results);
        (await ReadPermissionsAsync(tenant, roleId)).Except(afterPreview).Should().BeEquivalentTo(s_missing);
    }

    [Theory]
    [InlineData(null, 3)]
    [InlineData("system:audit:export", 1)]
    [InlineData("system:audit:export,billing:credits:read", 2)]
    [InlineData("system:audit:export,billing:credits:read,system:audit:view", 2)] // the role already holds the last one
    public async Task ReseedExistingTenantsAsync_ShouldAddOnlyTheNamedPermissions_WhenTheyAreGiven(string? named, int expected)
    {
        string[] missing = [.. s_missing, "billing:credits:read"];
        string[] held = [.. s_template.Except(missing)];
        var only = named?.Split(',');
        var tenant = NewTenantId();
        await CreateRoleAsync(tenant, TemplateId, TemplateName, TemplateId, held);

        await using var conn = await fixture.DataSource.OpenConnectionAsync();
        var preview = await ReseedExistingTenantsAsync([tenant], conn, only: only);
        var applied = await ReseedExistingTenantsAsync([tenant], conn, apply: true, only);

        var added = (await ReadPermissionsAsync(tenant, TemplateId)).Except(held).ToList();
        added.Should().HaveCount(expected).And.BeEquivalentTo(missing.Intersect(only ?? missing));
        applied.Results.Should().ContainSingle().Which.Permissions.Should().BeEquivalentTo(added);
        preview.Results.Should().ContainSingle().Which.Permissions.Should().BeEquivalentTo(added);
    }

    [Theory]
    [InlineData("", "empty")]
    [InlineData("platform:tenant:fly,system:audit:export", "platform:tenant:fly")]
    public async Task ReseedExistingTenantsAsync_ShouldRefuseAndWriteNothing_WhenTheNamedPermissionsAreEmptyOrUnknown(
        string named, string inTheRefusal)
    {
        var tenant = NewTenantId();
        await CreateRoleAsync(tenant, TemplateId, TemplateName, TemplateId, s_outdated);

        await using var conn = await fixture.DataSource.OpenConnectionAsync();
        var report = await ReseedExistingTenantsAsync(
            [tenant], conn, apply: true, named.Split(',', StringSplitOptions.RemoveEmptyEntries));

        report.Refusal.Should().Contain(inTheRefusal);
        report.Results.Should().BeEmpty();
        (await ReadPermissionsAsync(tenant, TemplateId)).Should().BeEquivalentTo(s_outdated);
    }

    // ------------------------------------------------------------------ helpers

    private static string NewTenantId() => $"reseed-{Guid.NewGuid():N}";

    private async Task<ReseedReport> ReseedAsync(params string[] tenantIds)
    {
        await using var conn = await fixture.DataSource.OpenConnectionAsync();
        return await ReseedExistingTenantsAsync(tenantIds, conn, apply: true);
    }

    private static IEnumerable<string> CancelThenYield(CancellationTokenSource cts, string tenantId)
    {
        cts.Cancel();
        yield return tenantId;
    }

    /// <summary>Runs <paramref name="run"/> while a trigger runs <paramref name="body"/> on each permission inserted for the tenant, or when its transaction commits.</summary>
    private async Task<T> WithInsertTriggerAsync<T>(string tenantId, string body, Func<Task<T>> run, bool atCommit = false)
    {
        // Both names carry the tenant's generated id, which is hexadecimal, so the text is safe to build.
        var trigger = $"on_insert_{tenantId.Replace('-', '_')}";
        await ExecuteAsync(
            $"CREATE FUNCTION {trigger}() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN {body} END $$; " +
            (atCommit
                ? $"CREATE CONSTRAINT TRIGGER {trigger} AFTER INSERT ON tenant_role_permissions DEFERRABLE INITIALLY DEFERRED "
                : $"CREATE TRIGGER {trigger} BEFORE INSERT ON tenant_role_permissions ") +
            $"FOR EACH ROW WHEN (NEW.tenant_id = '{tenantId}') EXECUTE FUNCTION {trigger}()");
        try
        {
            return await run();
        }
        finally
        {
            await ExecuteAsync($"DROP TRIGGER {trigger} ON tenant_role_permissions; DROP FUNCTION {trigger}()");
        }
    }

    private async Task CreateTenantAsync(string tenantId, TenantStatus status) =>
        await new PostgresTenantStore(fixture.DataSource)
            .UpsertAsync(new Tenant { TenantId = tenantId, Name = tenantId, Status = status });

    private async Task AddHoldersAsync(string tenantId, string roleId, int count)
    {
        await fixture.DataSource.ExecuteAsync(
            "WITH holders AS (INSERT INTO users (user_id, tenant_id, email, display_name, role, created_at) " +
            "  SELECT 'holder-' || n, @TenantId, 'holder-' || n || '@example.test', 'Holder', 2, now() " +
            "  FROM generate_series(1, @Count) AS n RETURNING tenant_id, user_id) " +
            "INSERT INTO user_roles (tenant_id, user_id, role_id) SELECT tenant_id, user_id, @RoleId FROM holders",
            p =>
            {
                p.Add(new NpgsqlParameter("TenantId", tenantId));
                p.Add(new NpgsqlParameter("RoleId", roleId));
                p.Add(new NpgsqlParameter("Count", count));
            },
            CancellationToken.None);
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var cmd = fixture.DataSource.CreateCommand(sql);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task CreateRoleAsync(
        string tenantId, string roleId, string name, string sourceTemplateId, string[] permissions)
    {
        // The reseed reports a tenant that is not stored as not found, so a role's tenant is stored too.
        await fixture.DataSource.ExecuteAsync(
            "INSERT INTO tenants (tenant_id, name, created_at, updated_at) VALUES (@TenantId, @TenantId, now(), now()) " +
            "ON CONFLICT (tenant_id) DO NOTHING",
            p => p.Add(new NpgsqlParameter("TenantId", tenantId)),
            CancellationToken.None);
        await fixture.DataSource.ExecuteAsync(
            "INSERT INTO tenant_roles (role_id, tenant_id, name, description, source_template_id, is_default) " +
            "VALUES (@RoleId, @TenantId, @Name, 'test role', @SourceTemplateId, true)",
            p =>
            {
                p.Add(new NpgsqlParameter("RoleId", roleId));
                p.Add(new NpgsqlParameter("TenantId", tenantId));
                p.Add(new NpgsqlParameter("Name", name));
                p.Add(new NpgsqlParameter("SourceTemplateId", sourceTemplateId));
            },
            CancellationToken.None);
        await fixture.DataSource.ExecuteAsync(
            "INSERT INTO tenant_role_permissions (tenant_id, role_id, permission_id) " +
            "SELECT @TenantId, @RoleId, p FROM unnest(@Permissions) AS p",
            p =>
            {
                p.Add(new NpgsqlParameter("TenantId", tenantId));
                p.Add(new NpgsqlParameter("RoleId", roleId));
                p.Add(new NpgsqlParameter("Permissions", permissions));
            },
            CancellationToken.None);
    }

    private async Task<IReadOnlyList<string>> ReadPermissionsAsync(string tenantId, string roleId) =>
        await fixture.DataSource.QueryListAsync(
            "SELECT permission_id FROM tenant_role_permissions WHERE tenant_id = @TenantId AND role_id = @RoleId",
            p =>
            {
                p.Add(new NpgsqlParameter("TenantId", tenantId));
                p.Add(new NpgsqlParameter("RoleId", roleId));
            },
            reader => reader.GetString(0),
            CancellationToken.None);
}
