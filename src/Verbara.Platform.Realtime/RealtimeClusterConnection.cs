namespace Verbara.Platform.Realtime;

/// <summary>
/// The connection string Realtime's leader election uses: <c>ConnectionStrings:Cluster</c>, falling back to
/// <c>ConnectionStrings:Postgres</c> so SMB / single-DB deployments don't need to split the connection. A blank
/// (empty or whitespace-only) value counts as not set, so it falls back or is refused instead of reaching
/// <c>NpgsqlDataSource.Create</c>, which fails on it with "Value cannot be null. (Parameter 'Host')".
/// </summary>
internal static class RealtimeClusterConnection
{
    /// <summary>The first of <c>ConnectionStrings:Cluster</c> and <c>ConnectionStrings:Postgres</c> that is not blank, or null.</summary>
    internal static string? Find(IConfiguration configuration) =>
        NotBlank(configuration.GetConnectionString("Cluster")) ?? NotBlank(configuration.GetConnectionString("Postgres"));

    private static string? NotBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
