// RBAC reseed CLI tool (Platform/ADR-0037). When a release adds permissions to the Platform Admin template, new
// roles are copied with them; a Platform Admin role that already exists gains them through this tool. The rules live
// in RoleTemplateSeeder; here are the arguments, the output and the exit code.
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Npgsql;
using Verbara.Platform.Storage.Postgres.Seeds;
using static Verbara.Platform.Storage.Postgres.Seeds.RoleTemplateSeeder;

namespace Verbara.Platform.Tools.RbacReseed;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args.Any(a => a is "--help" or "-h"))
        {
            Console.WriteLine(Usage);
            return args.Length == 0 ? 1 : 0;
        }

        var (options, usageError) = ReseedArguments.Parse(args);
        if (options is null)
        {
            return UsageError(usageError);
        }

        var connectionString = options.ConnectionString ?? Environment.GetEnvironmentVariable("CONNECTION_STRING");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return UsageError("a connection string is required: --connection, -c or the CONNECTION_STRING env var.");
        }

        NpgsqlConnection conn;
        try
        {
            conn = new NpgsqlConnection(connectionString);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The exception's message repeats parts of the text, and a badly quoted password can be one of them.
            return UsageError(
                "the connection string is not valid: check its keywords and its quotes. It is not shown, because it can hold a password.");
        }

        await using (conn)
        {
            return await RunAsync(conn, options);
        }
    }

    // Each tenant commits on its own, so its lines are printed when it is done. A signal, or an output that cannot be
    // written, stops the run between tenants or rolls back the one in progress; a commit that has begun is waited for.
    private static async Task<int> RunAsync(NpgsqlConnection conn, ReseedArguments options)
    {
        var done = new List<ReseedResult>();
        var outputLost = false;
        using var output = new StreamWriter(OpenOutput()) { AutoFlush = true };
        using var stop = new CancellationTokenSource();
        using var onInterrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Interrupt);
        using var onTerminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Interrupt);
        using var onHangUp = PosixSignalRegistration.Create(PosixSignal.SIGHUP, Interrupt);
        try
        {
            await conn.OpenAsync(stop.Token);
            Print(() => PrintHeader(output, conn, options));

            var tenantIds = options.Tenants ?? await ListTenantsToReseedAsync(conn, stop.Token);
            var report = await ReseedExistingTenantsAsync(
                tenantIds, conn, options.Apply, options.Only, PrintTenant, stop.Token);
            if (report.Refusal is not null)
            {
                Console.Error.WriteLine($"REFUSED, nothing was written: {report.Refusal}");
                return 1;
            }

            Print(() => PrintTotals(output, done, options));
            if (stop.IsCancellationRequested)
            {
                PrintRecord(done, options, outputLost, finished: true);
            }

            return report.Succeeded && !outputLost ? 0 : 1;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && stop.IsCancellationRequested)
        {
            Print(() => PrintTotals(output, done, options));
            PrintRecord(done, options, outputLost, finished: false);
            return 1;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Console.Error.WriteLine($"ERROR: {ex.Message}");
            return 1;
        }

        void Interrupt(PosixSignalContext context)
        {
            context.Cancel = true;
            stop.Cancel();
        }

        void PrintTenant(IReadOnlyList<ReseedResult> results)
        {
            done.AddRange(results);
            Print(() => PrintResults(output, results, options));
        }

        void Print(Action print)
        {
            if (outputLost)
            {
                return;
            }

            try
            {
                print();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                outputLost = true;
                stop.Cancel();
            }
        }
    }

    // The console's own stream drops, without an error, what it writes to a pipe that nobody reads any more. A file
    // stream reports it. A seekable output keeps the console's stream: a file stream would write at its own position,
    // over what the standard error wrote to the same file.
    private static Stream OpenOutput()
    {
        if (!OperatingSystem.IsWindows())
        {
            var stream = new FileStream(new SafeFileHandle(1, ownsHandle: false), FileAccess.Write, bufferSize: 0);
            if (!stream.CanSeek)
            {
                return stream;
            }

            stream.Dispose();
        }

        return Console.OpenStandardOutput();
    }

    // What an interrupted run did, whole, on the standard error: what read the standard output may have ended before the
    // last lines, as `tee` does on the same Ctrl-C.
    private static void PrintRecord(IReadOnlyList<ReseedResult> results, ReseedArguments options, bool outputLost, bool finished)
    {
        using var text = new StringWriter();
        text.WriteLine();
        text.WriteLine(outputLost
            ? "INTERRUPTED: the output could not be written, so it may lack tenants that are listed here."
            : "INTERRUPTED: the run was asked to stop.");
        text.WriteLine(finished
            ? "Every tenant had been processed."
            : "The run did not finish. Run it again to go on.");

        ReseedResult[] written = options.Apply
            ? [.. results.Where(r => r.Outcome == ReseedOutcome.Changed || r is { Outcome: ReseedOutcome.Failed, Role: not null })]
            : [];
        if (written.Length == 0)
        {
            text.WriteLine("This run changed no tenant.");
        }
        else
        {
            text.WriteLine("This run changed the tenants below, or may have changed them where the commit was not confirmed, and no other:");
            PrintResults(text, written, options);
            PrintTotals(text, results, options);
        }

        try
        {
            Console.Error.Write(text.ToString());
        }
        catch (IOException)
        {
            // The terminal is gone, and with it the last place to write to. The exit code still says it.
        }
    }

    private static int UsageError(string? message)
    {
        Console.Error.WriteLine($"ERROR: {message}");
        Console.Error.WriteLine("Run with --help for the options.");
        return 1;
    }

    private static void PrintHeader(TextWriter output, NpgsqlConnection conn, ReseedArguments options)
    {
        output.WriteLine("Verbara.Platform: reseed of the Platform Admin roles");
        output.WriteLine($"Database: {Printable(conn.Database)} at {Printable(conn.Host ?? "")}:{conn.Port}");
        output.WriteLine(options.Apply ? "Mode: apply" : "Mode: preview, nothing is written");
        if (options.Only is not null)
        {
            output.WriteLine($"Only these permissions: {string.Join(", ", options.Only)}");
        }

        output.WriteLine();
    }

    private static void PrintResults(TextWriter output, IReadOnlyList<ReseedResult> results, ReseedArguments options)
    {
        foreach (var result in results)
        {
            var mark = result.Outcome switch
            {
                ReseedOutcome.Changed => '+',
                ReseedOutcome.Failed => '?',
                _ => '-',
            };
            output.WriteLine($"  {Describe(result, options)}");
            foreach (var permission in result.Permissions)
            {
                output.WriteLine($"      {mark} {permission}");
            }
        }
    }

    private static void PrintTotals(TextWriter output, IReadOnlyList<ReseedResult> results, ReseedArguments options)
    {
        output.WriteLine();
        output.WriteLine(
            $"{(options.Apply ? "Changed" : "Would change")}: {Count(ReseedOutcome.Changed)} role(s), " +
            $"{results.Where(r => r.Outcome == ReseedOutcome.Changed).Sum(r => r.Permissions.Count)} permission(s). " +
            $"Already aligned: {Count(ReseedOutcome.Aligned)}. " +
            $"No Platform Admin role: {Count(ReseedOutcome.NoPlatformAdminRole)}. " +
            $"Skipped: {Count(ReseedOutcome.Skipped)}. " +
            $"Not found: {Count(ReseedOutcome.NotFound)}. " +
            $"Failed: {Count(ReseedOutcome.Failed)}.");

        if (Count(ReseedOutcome.Changed) > 0)
        {
            output.WriteLine();
            output.WriteLine(options.Apply ? WhenItTakesEffect : PreviewNote);
        }

        int Count(ReseedOutcome outcome) => results.Count(r => r.Outcome == outcome);
    }

    private static string Describe(ReseedResult result, ReseedArguments options)
    {
        var tenant = Printable(result.TenantId);
        if (result.Role is null)
        {
            return result.Outcome switch
            {
                ReseedOutcome.Skipped => $"{tenant}: skipped, the tenant is deleted",
                ReseedOutcome.NotFound => $"{tenant}: NOT FOUND, no tenant has this id",
                ReseedOutcome.Failed => $"{tenant}: FAILED, nothing was changed in this tenant: {Printable(result.Error ?? "")}",
                _ => $"{tenant}: no Platform Admin role",
            };
        }

        var role = $"{tenant}: role {Printable(result.Role.RoleId)} \"{Printable(result.Role.Name)}\", " +
            $"held by {result.Role.Holders} user(s)";
        var count = result.Permissions.Count;
        var lacks = options.Only is null ? $"{count} permission(s)" : $"{count} of the named permissions";
        return result.Outcome switch
        {
            ReseedOutcome.Changed => $"{role}: {(options.Apply ? "added" : "would add")} {count} permission(s)",
            ReseedOutcome.Aligned => $"{role}: already aligned{(options.Only is null ? "" : " with the named permissions")}",
            ReseedOutcome.Failed =>
                $"{role}: FAILED, the commit was not confirmed, so {count} permission(s) may have been added; " +
                $"run the preview for this tenant: {Printable(result.Error ?? "")}",
            _ => $"{role}: skipped, renamed or made by an administrator; it lacks {lacks}",
        };
    }

    // A tenant administrator chooses a role's name: a line break or an escape sequence in it must not write a line of
    // the report.
    private static string Printable(string text) => string.Concat(text.Select(c => char.IsControl(c) ? '?' : c));

    private const string PreviewNote =
        "Nothing was written. Compare the list with the release notes: a missing permission may be new, or one that an\n" +
        "administrator removed. Run again with --apply to add them, and with --only to limit them.";

    private const string WhenItTakesEffect =
        "When the new permissions take effect:\n" +
        "  * The server's own checks use them within five minutes. A support (impersonation) session that is already\n" +
        "    open keeps its permission list until a new one is started.\n" +
        "  * The console may show them later than that.\n" +
        "  * A permission reserved to the host tenant still has no effect in other tenants.\n" +
        "Keep this output: it is the only record of what was added.";

    private const string Usage = """
        Verbara.Platform: reseed of the Platform Admin roles

        After an upgrade, adds to the Platform Admin roles that already exist the permissions that their template
        gained. Without --apply it only shows what it would add.

        Usage:
          ./scripts/reseed-rbac.sh (--all | --tenants a,b) [--apply] [--only x,y] [--connection <conn-string>]

        Options:
          --all                 Every tenant that is not deleted.
          --tenants a,b         These tenants.
          --apply               Write. Without it, the run is a preview.
          --only x,y            Consider only these permissions, for example the ones the release notes name.
          --connection, -c      The connection string. Default: the CONNECTION_STRING env var.
          --help, -h            This text.

        Examples:
          ./scripts/reseed-rbac.sh --all
          ./scripts/reseed-rbac.sh --all --apply
          ./scripts/reseed-rbac.sh --tenants acme,globex --apply --only system:audit:export,billing:credits:read

        Behavior:
          * Start the new version of the platform first: it stores the template that this command reads.
          * It only adds. It removes no permission, creates no role and assigns none.
          * It can give back a permission that an administrator removed from a Platform Admin role. Read the preview.
          * It covers the roles that setup and provisioning create. A role that was renamed, or that an administrator
            made from the template, is listed with what it lacks and is not changed.
          * Each tenant is changed in full or not at all, and a tenant that fails does not stop the others.
          * Each tenant is listed when it is done. Ctrl-C ends the run: the tenants listed stay changed, and the one in
            progress is either finished and listed, or not changed. What was changed is then listed again on the
            standard error.
          * The output is the only record. Keep it in a file: ./scripts/reseed-rbac.sh --all --apply >> reseed.log 2>&1
          * Running it again is safe.

        Exit code: 0, or 1 for a usage error, a refusal, a run that did not finish, an output that could not be written, a
        tenant that failed or a named tenant that does not exist.
        """;
}
