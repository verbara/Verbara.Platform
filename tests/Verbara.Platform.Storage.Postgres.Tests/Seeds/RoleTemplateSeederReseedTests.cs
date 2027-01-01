using Verbara.Platform.Storage.Postgres.Seeds;
using Npgsql;
using Verbara.Sdk.Data.Npgsql;

namespace Verbara.Platform.Storage.Postgres.Tests.Seeds;

/// <summary>
/// Coverage for <see cref="RoleTemplateSeeder.ReseedExistingTenantsAsync"/>: a tenant whose Platform Admin role
/// pre-dates an expansion of the template picks up the new permissions and keeps every one it holds.
/// </summary>
[Collection("PostgresRbac")]
public sealed class RoleTemplateSeederReseedTests
{
    /// <summary>
    /// The seven R5.2 P0.9 dot-notation ids retired by ADR-0037. They were granted by
    /// <c>RoleTemplateSeeder</c> but never catalogued by <c>PermissionSeeder</c>, which is what
    /// aborted the un-transacted seeding loop with <c>23503</c>.
    /// </summary>
    private static readonly string[] RetiredPermissionIds =
    [
        "security.mfa.admin",
        "audit.read",
        "audit.export",
        "security.impersonation.manage",
        "retention.read",
        "retention.manage",
        "tenant.settings.write",
    ];

    private readonly PostgresRbacFixture _fixture;

    public RoleTemplateSeederReseedTests(PostgresRbacFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task ReseedExistingTenantsAsync_ShouldAddNewPermissions_WhenAllPermissionsExpanded()
    {
        await _fixture.ResetAsync();
        await using var conn = await OpenAsync();

        // Seed only a subset of permissions on tenant_a, simulating a tenant
        // provisioned before the R5.2 P0.9 catalog expansion.
        var legacyPerms = new[]
        {
            "users:user:view",
            "users:user:create",
        };
        await SeedTemplatesAsync();
        await CreateTenantWithPermissionsAsync(conn, "tenant-a", legacyPerms);

        var report = await RoleTemplateSeeder.ReseedExistingTenantsAsync(
            ["tenant-a"], conn, apply: true);

        var template = RoleTemplateSeeder.GetTemplatePermissions(RoleTemplateSeeder.PlatformAdminTemplateId);
        var result = report.Results.Should().ContainSingle().Which;
        result.TenantId.Should().Be("tenant-a");
        result.Outcome.Should().Be(RoleTemplateSeeder.ReseedOutcome.Changed);
        result.Permissions.Should().BeEquivalentTo(template.Except(legacyPerms));

        var stored = await ReadTenantPermissionsAsync(conn, "tenant-a");

        // ADR-0037 — the canonical domain:resource:action ids that replaced the retired R5.2 P0.9
        // dot-notation set. The retired ids were granted here but never catalogued by
        // PermissionSeeder, so they could never survive the FK onto permissions.
        stored.Should().Contain("system:mfa:manage");
        stored.Should().Contain("system:audit:view");
        stored.Should().Contain("system:audit:export");
        stored.Should().Contain("system:impersonation:manage");
        stored.Should().Contain("system:retention:view");
        stored.Should().Contain("system:retention:manage");
        // security.jwt.rotate keeps its dot spelling — the one dot id that IS catalogued (ADR-0037).
        stored.Should().Contain("security.jwt.rotate");
        // tenant.settings.write was dropped without replacement; system:tenant:configure covers it.
        stored.Should().NotContain(RetiredPermissionIds,
            "the R5.2 P0.9 dot-notation ids are retired and uncatalogued; re-seeding must never " +
            "re-introduce them (ADR-0037)");

        stored.Should().BeEquivalentTo(template);
    }

    [Fact]
    public async Task ReseedExistingTenantsAsync_ShouldKeepARetiredPermission_WhenTheTemplateNoLongerHoldsIt()
    {
        await _fixture.ResetAsync();
        await using var conn = await OpenAsync();

        await SeedTemplatesAsync();
        await InsertExtraPermissionAsync(conn, "legacy:retired:permission");

        // The role holds the whole template and a permission that the template no longer holds.
        string[] seededPerms =
        [
            .. RoleTemplateSeeder.GetTemplatePermissions(RoleTemplateSeeder.PlatformAdminTemplateId),
            "legacy:retired:permission",
        ];
        await CreateTenantWithPermissionsAsync(conn, "tenant-b", seededPerms);

        var report = await RoleTemplateSeeder.ReseedExistingTenantsAsync(
            ["tenant-b"], conn, apply: true);

        report.Results.Should().ContainSingle().Which.Outcome.Should().Be(RoleTemplateSeeder.ReseedOutcome.Aligned);
        (await ReadTenantPermissionsAsync(conn, "tenant-b")).Should().BeEquivalentTo(seededPerms);
    }

    [Fact]
    public async Task ReseedExistingTenantsAsync_ShouldBeIdempotent_WhenRunTwice()
    {
        await _fixture.ResetAsync();
        await using var conn = await OpenAsync();

        await SeedTemplatesAsync();
        await CreateTenantWithPermissionsAsync(conn, "tenant-c",
            ["users:user:view"]);

        // The first run brings the role up to the template.
        var first = await RoleTemplateSeeder.ReseedExistingTenantsAsync(
            ["tenant-c"], conn, apply: true);
        first.Results.Should().ContainSingle().Which.Outcome.Should().Be(RoleTemplateSeeder.ReseedOutcome.Changed);

        // Second run on the same tenant must be a no-op.
        var second = await RoleTemplateSeeder.ReseedExistingTenantsAsync(
            ["tenant-c"], conn, apply: true);
        var result = second.Results.Should().ContainSingle().Which;
        result.Outcome.Should().Be(RoleTemplateSeeder.ReseedOutcome.Aligned);
        result.Permissions.Should().BeEmpty();
        second.Succeeded.Should().BeTrue();
    }

    [Fact]
    public async Task ReseedExistingTenantsAsync_ShouldHandleEmptyTenantList_Gracefully()
    {
        await _fixture.ResetAsync();
        await using var conn = await OpenAsync();
        await SeedTemplatesAsync();

        var report = await RoleTemplateSeeder.ReseedExistingTenantsAsync(
            [], conn, apply: true);

        report.Results.Should().BeEmpty();
        report.Succeeded.Should().BeTrue();
    }

    [Fact]
    public async Task ReseedExistingTenantsAsync_ShouldOnlyAffectPlatformAdminRole_NotOtherRoles()
    {
        await _fixture.ResetAsync();
        await using var conn = await OpenAsync();

        await SeedTemplatesAsync();
        await CreateTenantWithPermissionsAsync(conn, "tenant-d",
            ["users:user:view"]);

        // Add an `agent` role to the same tenant with a tiny permission set
        // unrelated to the canonical platform_admin catalog.
        await CreateRoleAsync(conn, "tenant-d", "agent", "Agent",
            ["contacts:conversation:handle"]);

        await RoleTemplateSeeder.ReseedExistingTenantsAsync(
            ["tenant-d"], conn, apply: true);

        // platform_admin now holds its whole template.
        var adminPerms = await ReadTenantPermissionsAsync(conn, "tenant-d");
        adminPerms.Should().BeEquivalentTo(
            RoleTemplateSeeder.GetTemplatePermissions(RoleTemplateSeeder.PlatformAdminTemplateId));

        // agent role must remain untouched — exactly the one permission seeded.
        var agentPerms = await ReadRolePermissionsAsync(conn, "tenant-d", "agent");
        agentPerms.Should().BeEquivalentTo(["contacts:conversation:handle"]);
    }

    // ------------------------------------------------------------------ helpers

    private async Task<NpgsqlConnection> OpenAsync()
    {
        var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        return conn;
    }

    // The catalog and the templates as the platform stores them at start-up: the reseed copies the stored template.
    private async Task SeedTemplatesAsync()
    {
        await using var dataSource = NpgsqlDataSource.Create(_fixture.ConnectionString);
        await PermissionSeeder.SeedAsync(dataSource);
        await RoleTemplateSeeder.SeedAsync(dataSource);
    }

    private static async Task InsertExtraPermissionAsync(NpgsqlConnection conn, string permissionId)
    {
        await conn.ExecuteAsync(
            "INSERT INTO permissions (permission_id, category, resource, action, description, implies) " +
            "VALUES (@Id, 'legacy', 'legacy', 'legacy', 'retired in current code', ARRAY[]::text[])",
            p => p.Add(new NpgsqlParameter("Id", permissionId)), null, CancellationToken.None);
    }

    private static async Task CreateTenantWithPermissionsAsync(
        NpgsqlConnection conn, string tenantId, IEnumerable<string> permissions)
    {
        await conn.ExecuteAsync(
            "INSERT INTO tenants (tenant_id, name, created_at, updated_at) VALUES (@TenantId, @TenantId, now(), now())",
            p => p.Add(new NpgsqlParameter("TenantId", tenantId)), null, CancellationToken.None);
        await CreateRoleAsync(conn, tenantId, RoleTemplateSeeder.PlatformAdminTemplateId, "Platform Admin", permissions);
    }

    private static async Task CreateRoleAsync(
        NpgsqlConnection conn, string tenantId, string roleId, string name, IEnumerable<string> permissions)
    {
        await conn.ExecuteAsync(
            "INSERT INTO tenant_roles (role_id, tenant_id, name, description, source_template_id, is_default) " +
            "VALUES (@RoleId, @TenantId, @Name, 'fixture role', @RoleId, true) " +
            "ON CONFLICT (tenant_id, role_id) DO NOTHING",
            p =>
            {
                p.Add(new NpgsqlParameter("RoleId", roleId));
                p.Add(new NpgsqlParameter("TenantId", tenantId));
                p.Add(new NpgsqlParameter("Name", name));
            }, null, CancellationToken.None);

        foreach (var perm in permissions)
        {
            await conn.ExecuteAsync(
                "INSERT INTO tenant_role_permissions (tenant_id, role_id, permission_id) " +
                "VALUES (@TenantId, @RoleId, @PermissionId) " +
                "ON CONFLICT (tenant_id, role_id, permission_id) DO NOTHING",
                p =>
                {
                    p.Add(new NpgsqlParameter("TenantId", tenantId));
                    p.Add(new NpgsqlParameter("RoleId", roleId));
                    p.Add(new NpgsqlParameter("PermissionId", perm));
                }, null, CancellationToken.None);
        }
    }

    private static Task<IReadOnlyCollection<string>> ReadTenantPermissionsAsync(
        NpgsqlConnection conn, string tenantId) =>
        ReadRolePermissionsAsync(conn, tenantId, RoleTemplateSeeder.PlatformAdminTemplateId);

    private static async Task<IReadOnlyCollection<string>> ReadRolePermissionsAsync(
        NpgsqlConnection conn, string tenantId, string roleId)
    {
        var rows = new List<string>();
        await using var cmd = new NpgsqlCommand(
            "SELECT permission_id FROM tenant_role_permissions " +
            "WHERE tenant_id = @TenantId AND role_id = @RoleId", conn);
        cmd.Parameters.Add(new NpgsqlParameter("TenantId", tenantId));
        cmd.Parameters.Add(new NpgsqlParameter("RoleId", roleId));
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            rows.Add(reader.GetString(0));
        return rows;
    }
}
