using FluentAssertions.Execution;
using Npgsql;
using Verbara.Platform.Storage.Postgres.Seeds;
using Verbara.Platform.Storage.Postgres.Stores;
using Verbara.Platform.Storage.Postgres.Tests.Stores;
using Verbara.Sdk.Data.Npgsql;
using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Storage.Postgres.Tests.Seeds;

/// <summary>
/// rbac-reseed-reaches-every-platform-admin tasks 1.2 to 1.5: which roles and tenants the reseed covers, that it
/// only adds, and that one tenant's failure does not stop the others. On the pinned PostgreSQL 18 with the real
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

    [Fact]
    public async Task ReseedExistingTenantsAsync_ShouldNotChangeTheRole_WhenItComesFromAnotherTemplate()
    {
        var tenant = NewTenantId();
        var roleId = $"role_platform_admin_{tenant}";
        await CreateRoleAsync(tenant, roleId, TemplateName, "admin", s_outdated);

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
        await new PostgresTenantStore(fixture.DataSource)
            .UpsertAsync(new Tenant { TenantId = tenant, Name = tenant, Status = status });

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

        // Both names carry the second tenant's generated id, which is hexadecimal, so the text is safe to build.
        var trigger = $"refuse_{second.Replace('-', '_')}";
        await ExecuteAsync(
            $"CREATE FUNCTION {trigger}() RETURNS trigger LANGUAGE plpgsql AS " +
            "$$ BEGIN RAISE EXCEPTION 'insert refused by the test trigger'; END $$; " +
            $"CREATE TRIGGER {trigger} BEFORE INSERT ON tenant_role_permissions " +
            $"FOR EACH ROW WHEN (NEW.tenant_id = '{second}') EXECUTE FUNCTION {trigger}()");
        try
        {
            var act = () => ReseedAsync(first, second, third);

            using var scope = new AssertionScope();
            await act.Should().NotThrowAsync();
            s_missing.Intersect(await ReadPermissionsAsync(first, TemplateId)).Should().BeEquivalentTo(s_missing, "the first tenant is updated");
            (await ReadPermissionsAsync(second, TemplateId)).Should().BeEquivalentTo(s_outdated, "the second tenant is unchanged");
            s_missing.Intersect(await ReadPermissionsAsync(third, TemplateId)).Should().BeEquivalentTo(s_missing, "the third tenant is updated");
        }
        finally
        {
            await ExecuteAsync($"DROP TRIGGER {trigger} ON tenant_role_permissions; DROP FUNCTION {trigger}()");
        }
    }

    // ------------------------------------------------------------------ helpers

    private static string NewTenantId() => $"reseed-{Guid.NewGuid():N}";

    private async Task ReseedAsync(params string[] tenantIds)
    {
        await using var conn = await fixture.DataSource.OpenConnectionAsync();
        await RoleTemplateSeeder.ReseedExistingTenantsAsync(tenantIds, conn);
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var cmd = fixture.DataSource.CreateCommand(sql);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task CreateRoleAsync(
        string tenantId, string roleId, string name, string sourceTemplateId, string[] permissions)
    {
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
