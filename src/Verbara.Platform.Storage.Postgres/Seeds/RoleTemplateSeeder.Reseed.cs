using System.Data;
using Npgsql;
using NpgsqlTypes;
using Verbara.Platform.Core;
using Verbara.Platform.Identity;
using Verbara.Sdk.Data.Npgsql;
using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Storage.Postgres.Seeds;

/// <summary>
/// The reseed an operator runs with <c>tools/RbacReseed</c> after an upgrade: it gives the Platform Admin roles that
/// already exist the permissions their template gained later (Platform/ADR-0037).
/// </summary>
public static partial class RoleTemplateSeeder
{
    /// <summary>What the reseed found, or did, for a tenant or for one of its roles.</summary>
    public enum ReseedOutcome
    {
        /// <summary>The role gained the listed permissions; in a preview, it would gain them.</summary>
        Changed,

        /// <summary>The role already holds every permission considered.</summary>
        Aligned,

        /// <summary>The tenant has no role made from the Platform Admin template.</summary>
        NoPlatformAdminRole,

        /// <summary>
        /// Left unchanged on purpose: a role made from the template that was renamed or that an administrator created,
        /// or, when the result names no role, a deleted tenant.
        /// </summary>
        Skipped,

        /// <summary>No tenant is stored under that id.</summary>
        NotFound,

        /// <summary>
        /// <see cref="ReseedResult.Error"/> says why. When the result names no role, the tenant was rolled back whole.
        /// When it names one, the server did not confirm the commit, so the listed permissions may have been added.
        /// </summary>
        Failed,
    }

    /// <summary>One line of the report: a role of a tenant, or the tenant itself when it names no role.</summary>
    /// <param name="TenantId">The tenant.</param>
    /// <param name="Outcome">What happened.</param>
    /// <param name="Role">The role, or <see langword="null"/> when the line is about the tenant.</param>
    /// <param name="Permissions">
    /// In ordinal order: the permissions the role gained (or would gain) when it is
    /// <see cref="ReseedOutcome.Changed"/>, the ones it lacks when it is <see cref="ReseedOutcome.Skipped"/>, and the
    /// ones it may have gained when it is <see cref="ReseedOutcome.Failed"/>.
    /// </param>
    /// <param name="Error">The error of a failed tenant.</param>
    public sealed record ReseedResult(
        string TenantId,
        ReseedOutcome Outcome,
        ReseedRole? Role,
        IReadOnlyList<string> Permissions,
        string? Error = null);

    /// <summary>A role the reseed looked at.</summary>
    /// <param name="RoleId">The role's id.</param>
    /// <param name="Name">The role's name.</param>
    /// <param name="Holders">How many users hold it.</param>
    public sealed record ReseedRole(string RoleId, string Name, int Holders);

    /// <summary>The outcome of a run.</summary>
    /// <param name="Refusal">Why nothing was done, or <see langword="null"/> when the run took place.</param>
    /// <param name="Results">One entry per tenant and role, in the order the tenants were given.</param>
    public sealed record ReseedReport(string? Refusal, IReadOnlyList<ReseedResult> Results)
    {
        /// <summary>Whether the run did all it was asked: not refused, no tenant failed and none was unknown.</summary>
        public bool Succeeded =>
            Refusal is null
            && Results.All(r => r.Outcome is not (ReseedOutcome.Failed or ReseedOutcome.NotFound));
    }

    // The two conditions the write and the preview share.
    private const string ReseedCoveredRole = "tr.role_id = ANY(@RoleIds) AND lower(tr.name) = lower(rt.name)";
    private const string ReseedConsideredPermission = "(@Only::text[] IS NULL OR rtp.permission_id = ANY(@Only))";

    private const string ReseedInsertSql =
        "INSERT INTO tenant_role_permissions (tenant_id, role_id, permission_id) " +
        "SELECT tr.tenant_id, tr.role_id, rtp.permission_id " +
        "FROM tenant_roles tr " +
        "JOIN role_templates rt ON rt.template_id = tr.source_template_id " +
        "JOIN role_template_permissions rtp ON rtp.template_id = rt.template_id " +
        "WHERE tr.tenant_id = @TenantId " +
        "  AND tr.source_template_id = @TemplateId " +
        "  AND " + ReseedCoveredRole +
        "  AND " + ReseedConsideredPermission +
        " ON CONFLICT (tenant_id, role_id, permission_id) DO NOTHING " +
        "RETURNING role_id, permission_id";

    private const string ReseedRolesSql =
        "SELECT tr.role_id, tr.name, " + ReseedCoveredRole + " AS covered, " +
        "  (SELECT count(*) FROM user_roles ur WHERE ur.tenant_id = tr.tenant_id AND ur.role_id = tr.role_id) AS holders, " +
        "  ARRAY(SELECT rtp.permission_id FROM role_template_permissions rtp " +
        "        WHERE rtp.template_id = rt.template_id AND " + ReseedConsideredPermission +
        "          AND NOT EXISTS (SELECT 1 FROM tenant_role_permissions trp " +
        "                          WHERE trp.tenant_id = tr.tenant_id AND trp.role_id = tr.role_id " +
        "                            AND trp.permission_id = rtp.permission_id)) AS missing " +
        "FROM tenant_roles tr " +
        "JOIN role_templates rt ON rt.template_id = tr.source_template_id " +
        "WHERE tr.tenant_id = @TenantId AND tr.source_template_id = @TemplateId " +
        "ORDER BY tr.role_id";

    /// <summary>
    /// The ids of the tenants the <c>RbacReseed</c> CLI tool covers when it is asked for all of them, in id order:
    /// every tenant that is not <see cref="TenantStatus.Deleted"/>, because any other can be served again.
    /// </summary>
    public static async Task<IReadOnlyList<string>> ListTenantsToReseedAsync(
        NpgsqlConnection conn,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(conn);

        await using var cmd = new NpgsqlCommand(
            "SELECT tenant_id FROM tenants WHERE status <> @Deleted ORDER BY tenant_id", conn);
        cmd.Parameters.Add(new NpgsqlParameter("Deleted", NpgsqlDbType.Integer) { Value = (int)TenantStatus.Deleted });
        return await ReadStringsAsync(cmd, ct);
    }

    /// <summary>
    /// Adds to each tenant's Platform Admin role the permissions that the stored template holds and the role lacks.
    /// Nothing is ever removed. Without <paramref name="apply"/> nothing is written, and the report lists what would
    /// be added.
    /// </summary>
    /// <param name="tenantIds">The tenants; a deleted one is skipped and an unknown one is reported.</param>
    /// <param name="conn">An open connection. It is opened again when a tenant's failure closed it.</param>
    /// <param name="apply">Whether to write.</param>
    /// <param name="only">
    /// The permissions to consider, or <see langword="null"/> for the whole template. An empty list is refused.
    /// </param>
    /// <param name="onTenantDone">
    /// Receives each tenant's results as soon as that tenant is done, before the next one starts. A run that is cancelled
    /// returns no report, and these are then the record of what it added.
    /// </param>
    /// <param name="ct">
    /// Cancellation ends the run; the tenants already done stay done, and each was given to <paramref name="onTenantDone"/>.
    /// </param>
    /// <remarks>
    /// <para>
    /// A role is covered while its id is one the product gives the copy
    /// (<see cref="DefaultTenantRole.CopyRoleIdsFor"/>), its source is the template and its name is still the
    /// template's, ignoring case. The name matters: an administrator may have renamed the role, cut it down and given
    /// it to other people. Any other role made from the template is reported with what it lacks.
    /// </para>
    /// <para>
    /// The run is refused, before any write, when the stored template lacks a permission that this version's template
    /// holds (the new version of the platform has not started yet), or when <paramref name="only"/> names a permission
    /// that the stored template does not hold.
    /// </para>
    /// <para>
    /// Each tenant has its own transaction: one that fails is rolled back whole and reported, and the run continues.
    /// </para>
    /// </remarks>
    public static async Task<ReseedReport> ReseedExistingTenantsAsync(
        IEnumerable<string> tenantIds,
        NpgsqlConnection conn,
        bool apply = false,
        IReadOnlyCollection<string>? only = null,
        Action<IReadOnlyList<ReseedResult>>? onTenantDone = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(tenantIds);
        ArgumentNullException.ThrowIfNull(conn);

        if (await FindReseedRefusalAsync(conn, only, ct) is { } refusal)
        {
            return new ReseedReport(refusal, []);
        }

        var onlyIds = only?.ToArray();
        var results = new List<ReseedResult>();
        foreach (var tenantId in tenantIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            IReadOnlyList<ReseedResult> ofTenant;
            try
            {
                if (conn.State != ConnectionState.Open)
                {
                    await conn.CloseAsync();
                    await conn.OpenAsync(ct);
                }

                ofTenant = await ReseedTenantAsync(conn, tenantId, apply, onlyIds, ct);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && !ct.IsCancellationRequested)
            {
                // The transaction was disposed uncommitted: none of this tenant's writes survive.
                ofTenant = [new ReseedResult(tenantId, ReseedOutcome.Failed, null, [], ex.Message)];
            }

            results.AddRange(ofTenant);
            onTenantDone?.Invoke(ofTenant);
        }

        return new ReseedReport(null, results);
    }

    private static async Task<string?> FindReseedRefusalAsync(
        NpgsqlConnection conn, IReadOnlyCollection<string>? only, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT permission_id FROM role_template_permissions WHERE template_id = @TemplateId", conn);
        cmd.Parameters.Add(new NpgsqlParameter("TemplateId", NpgsqlDbType.Text) { Value = PlatformAdminTemplateId });
        var stored = await ReadStringsAsync(cmd, ct);

        var notStored = GetTemplatePermissions(PlatformAdminTemplateId).Except(stored, StringComparer.Ordinal).ToList();
        if (notStored.Count > 0)
        {
            return "the database's Platform Admin template lacks permissions of this version: " +
                $"{string.Join(", ", notStored)}. Start the new version of the platform first, then run the reseed.";
        }

        if (only is null)
        {
            return null;
        }

        if (only.Count == 0)
        {
            return "the list of permissions to consider is empty.";
        }

        var unknown = only.Except(stored, StringComparer.Ordinal).ToList();
        return unknown.Count > 0
            ? $"the Platform Admin template does not hold: {string.Join(", ", unknown)}."
            : null;
    }

    private static async Task<IReadOnlyList<ReseedResult>> ReseedTenantAsync(
        NpgsqlConnection conn, string tenantId, bool apply, string[]? only, CancellationToken ct)
    {
        await using var tx = await conn.BeginTransactionAsync(ct);

        switch (await ReadTenantStatusAsync(conn, tx, tenantId, ct))
        {
            case null:
                return [new ReseedResult(tenantId, ReseedOutcome.NotFound, null, [])];
            case TenantStatus.Deleted:
                return [new ReseedResult(tenantId, ReseedOutcome.Skipped, null, [])];
            default:
                break;
        }

        // The write comes first, so the roles are read as it left them and every row it added is in the report.
        var added = apply
            ? await AddMissingPermissionsAsync(conn, tx, tenantId, only, ct)
            : Enumerable.Empty<(string RoleId, string PermissionId)>().ToLookup(row => row.RoleId, row => row.PermissionId);
        var results = await ReadReseedResultsAsync(conn, tx, tenantId, apply, only, added, ct);
        try
        {
            // Not cancellable: a commit that was cut short could have taken place without a record of it.
            await tx.CommitAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && added.Count > 0 && !IsRefusalOfTheServer(ex))
        {
            return
            [
                .. results.Select(r => r.Outcome == ReseedOutcome.Changed
                    ? r with { Outcome = ReseedOutcome.Failed, Error = ex.Message }
                    : r),
            ];
        }

        return results.Count > 0
            ? results
            : [new ReseedResult(tenantId, ReseedOutcome.NoPlatformAdminRole, null, [])];
    }

    // An ERROR is the server's answer that it rolled back. A lost connection, or a FATAL that ends the session, is not:
    // the commit may have taken place before it.
    private static bool IsRefusalOfTheServer(Exception ex) => ex is PostgresException { InvariantSeverity: "ERROR" };

    // The facade has no connection-scoped query, and these reads must run inside the tenant's transaction, so they
    // use a raw (AOT-safe) NpgsqlCommand.
    private static async Task<TenantStatus?> ReadTenantStatusAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, string tenantId, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT status FROM tenants WHERE tenant_id = @TenantId", conn, tx);
        cmd.Parameters.Add(new NpgsqlParameter("TenantId", NpgsqlDbType.Text) { Value = tenantId });
        return await cmd.ExecuteScalarAsync(ct) is int status ? (TenantStatus)status : null;
    }

    private static async Task<ILookup<string, string>> AddMissingPermissionsAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, string tenantId, string[]? only, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(ReseedInsertSql, conn, tx);
        BindReseed(cmd.Parameters, tenantId, only);
        var rows = new List<(string RoleId, string PermissionId)>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            rows.Add((reader.GetString("role_id"), reader.GetString("permission_id")));
        }

        return rows.ToLookup(row => row.RoleId, row => row.PermissionId, StringComparer.Ordinal);
    }

    private static async Task<IReadOnlyList<ReseedResult>> ReadReseedResultsAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        string tenantId,
        bool apply,
        string[]? only,
        ILookup<string, string> added,
        CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(ReseedRolesSql, conn, tx);
        BindReseed(cmd.Parameters, tenantId, only);
        var results = new List<ReseedResult>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var role = new ReseedRole(
                reader.GetString("role_id"), reader.GetString("name"), (int)reader.GetInt64("holders"));
            var covered = reader.GetBoolean("covered");
            var missing = reader.GetFieldValue<string[]>(reader.GetOrdinal("missing"));

            string[] gained = [.. added[role.RoleId]];
            if (covered && !apply)
            {
                gained = missing;
            }

            var (outcome, permissions) = gained.Length > 0 ? (ReseedOutcome.Changed, gained)
                : covered ? (ReseedOutcome.Aligned, [])
                : (ReseedOutcome.Skipped, missing);
            results.Add(new ReseedResult(
                tenantId, outcome, role, [.. permissions.Order(StringComparer.Ordinal)]));
        }

        return results;
    }

    private static void BindReseed(NpgsqlParameterCollection parameters, string tenantId, string[]? only)
    {
        parameters.Add(new NpgsqlParameter("TenantId", NpgsqlDbType.Text) { Value = tenantId });
        parameters.Add(new NpgsqlParameter("TemplateId", NpgsqlDbType.Text) { Value = PlatformAdminTemplateId });
        parameters.Add(new NpgsqlParameter("RoleIds", NpgsqlDbType.Array | NpgsqlDbType.Text)
        {
            Value = DefaultTenantRole.CopyRoleIdsFor(PlatformAdminTemplateId, new TenantId(tenantId)).ToArray(),
        });
        parameters.Add(new NpgsqlParameter("Only", NpgsqlDbType.Array | NpgsqlDbType.Text)
        {
            Value = (object?)only ?? DBNull.Value,
        });
    }

    private static async Task<List<string>> ReadStringsAsync(NpgsqlCommand cmd, CancellationToken ct)
    {
        var values = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            values.Add(reader.GetString(0));
        }

        return values;
    }
}
