namespace Verbara.Platform.Tools.RbacReseed;

/// <summary>The command's arguments.</summary>
/// <param name="Tenants">The named tenants, or <see langword="null"/> for <c>--all</c>.</param>
/// <param name="Apply">Whether to write.</param>
/// <param name="Only">The permissions to consider, or <see langword="null"/> for the whole template.</param>
/// <param name="ConnectionString">The connection string given as an argument, if any.</param>
internal sealed record ReseedArguments(
    IReadOnlyList<string>? Tenants, bool Apply, IReadOnlyList<string>? Only, string? ConnectionString)
{
    /// <summary>
    /// Reads the arguments. Anything unknown, repeated or without its value is an error, because a misspelled
    /// <c>--only</c> that was ignored would widen the run.
    /// </summary>
    public static (ReseedArguments? Options, string? Error) Parse(string[] args)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            var name = args[i] == "-c" ? "--connection" : args[i];
            var value = "";
            switch (name)
            {
                case "--all" or "--apply":
                    break;
                case "--tenants" or "--only" or "--connection":
                    if (i + 1 == args.Length || args[i + 1].StartsWith('-'))
                    {
                        return (null, $"{name} needs a value.");
                    }

                    value = args[++i];
                    break;
                default:
                    // Only an option's own name is repeated: the rest can be a piece of a connection string.
                    return (null, name.StartsWith('-') ? $"unknown argument '{name.Split('=')[0]}'." : "an argument is not an option.");
            }

            if (!values.TryAdd(name, value))
            {
                return (null, $"{name} was given twice.");
            }
        }

        var tenants = values.TryGetValue("--tenants", out var tenantList) ? Split(tenantList) : null;
        if (values.ContainsKey("--all") == (tenants is not null))
        {
            return (null, "provide either --all or --tenants tenant-a,tenant-b.");
        }

        if (tenants is { Length: 0 })
        {
            return (null, "--tenants names no tenant.");
        }

        var only = values.TryGetValue("--only", out var permissionList) ? Split(permissionList) : null;
        return (new ReseedArguments(tenants, values.ContainsKey("--apply"), only, values.GetValueOrDefault("--connection")), null);
    }

    private static string[] Split(string list) =>
        list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
