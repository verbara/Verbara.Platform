using System.Diagnostics;
using Npgsql;
using Verbara.Platform.Core;
using Verbara.Platform.Storage.Postgres.Seeds;
using Verbara.Platform.Storage.Postgres.Stores;
using Verbara.Platform.Storage.Postgres.Tests.Stores;
using Verbara.Sdk.Data.Npgsql;
using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Storage.Postgres.Tests.Cli;

/// <summary>
/// rbac-reseed-reaches-every-platform-admin task 2.3: the arguments, the output and the exit code of
/// <c>tools/RbacReseed</c>, run as its own process the way an operator runs it. Which roles and permissions a run
/// covers is tested in <c>RoleTemplateSeederReseedCoverageTests</c>.
/// </summary>
[Trait("Category", "Integration")]
public sealed class RbacReseedCommandTests(PinnedPostgres18MigrationsFixture fixture)
    : IClassFixture<PinnedPostgres18MigrationsFixture>, IAsyncLifetime
{
    private const string Missing = "platform:tenant:impersonate";

    private static readonly string[] s_takesEffect =
    [
        "The server's own checks use them within five minutes",
        "A support (impersonation) session that is already",
        "keeps its permission list until a new one is started",
        "The console may show them later than that",
        "A permission reserved to the host tenant still has no effect in other tenants",
    ];

    public async Task InitializeAsync()
    {
        await PermissionSeeder.SeedAsync(fixture.DataSource);
        await RoleTemplateSeeder.SeedAsync(fixture.DataSource);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Reseed_ShouldShowThenAddThenReportAligned_WhenItRunsAsAPreviewAndThenTwiceWithApply()
    {
        var tenant = await TenantWithOutdatedRoleAsync();
        var role = $"{tenant}: role role_platform_admin_{tenant} \"Platform Admin\", held by 0 user(s)";
        var target = new NpgsqlConnectionStringBuilder(fixture.ConnectionString);

        var preview = await RunAsync("--tenants", tenant);
        var heldAfterPreview = await HoldsMissingAsync(tenant);
        var applied = await RunAsync("--tenants", tenant, "--apply");
        var heldAfterApply = await HoldsMissingAsync(tenant);
        var again = await RunAsync("--tenants", tenant, "--apply");

        preview.ExitCode.Should().Be(0, "{0}", preview);
        preview.StandardOutput.Should().Contain("Mode: preview, nothing is written")
            .And.Contain($"{role}: would add 1 permission(s)").And.Contain($"+ {Missing}")
            .And.Contain($"Database: {target.Database} at {target.Host}:{target.Port}")
            .And.NotContainAny(s_takesEffect);
        heldAfterPreview.Should().BeFalse();

        applied.ExitCode.Should().Be(0, "{0}", applied);
        applied.StandardOutput.Should().Contain($"{role}: added 1 permission(s)").And.Contain($"+ {Missing}")
            .And.ContainAll(s_takesEffect);
        heldAfterApply.Should().BeTrue();

        again.ExitCode.Should().Be(0, "{0}", again);
        again.StandardOutput.Should().Contain($"{role}: already aligned").And.NotContainAny(s_takesEffect);
    }

    [Fact]
    public async Task Reseed_ShouldCoverEveryTenantThatIsNotDeleted_WhenItRunsForAll()
    {
        var covered = new List<string>();
        foreach (var status in Enum.GetValues<TenantStatus>().Where(s => s != TenantStatus.Deleted))
        {
            covered.Add(await TenantWithOutdatedRoleAsync(status));
        }

        var deleted = await TenantWithOutdatedRoleAsync(TenantStatus.Deleted);

        var run = await RunAsync("--all", "--apply");

        run.ExitCode.Should().Be(0, "{0}", run);
        covered.Should().HaveCount(5);
        foreach (var tenant in covered)
        {
            (await HoldsMissingAsync(tenant)).Should().BeTrue("{0}", run);
        }

        (await HoldsMissingAsync(deleted)).Should().BeFalse();
        run.StandardOutput.Should().NotContain(deleted);
    }

    [Fact]
    public async Task Reseed_ShouldNameTheTenantAndExitWithOne_WhenANamedTenantIsNotStoredOrIsDeleted()
    {
        var tenant = await TenantWithOutdatedRoleAsync();
        var deleted = await TenantWithOutdatedRoleAsync(TenantStatus.Deleted);

        var onlyDeleted = await RunAsync("--tenants", deleted, "--apply");
        var run = await RunAsync("--tenants", $"acmee, {tenant}", "--apply");

        onlyDeleted.ExitCode.Should().Be(0, "{0}", onlyDeleted);
        onlyDeleted.StandardOutput.Should().Contain($"{deleted}: skipped, the tenant is deleted");
        run.ExitCode.Should().Be(1, "{0}", run);
        run.StandardOutput.Should().Contain("acmee: NOT FOUND");
        (await HoldsMissingAsync(tenant)).Should().BeTrue("the other tenant is still processed");
    }

    [Fact]
    public async Task Reseed_ShouldNameTheTenantAndTheErrorAndExitWithOne_WhenATenantFails()
    {
        var tenant = await TenantWithOutdatedRoleAsync();
        // The name is a generated hexadecimal id, so the text is safe to build.
        var constraint = $"refuse_{tenant.Replace('-', '_')}";
        await ExecuteAsync(
            $"ALTER TABLE tenant_role_permissions ADD CONSTRAINT {constraint} CHECK (tenant_id <> '{tenant}') NOT VALID");
        try
        {
            var run = await RunAsync("--tenants", tenant, "--apply");

            run.ExitCode.Should().Be(1, "{0}", run);
            run.StandardOutput.Should().Contain($"{tenant}: FAILED").And.Contain(constraint);
        }
        finally
        {
            await ExecuteAsync($"ALTER TABLE tenant_role_permissions DROP CONSTRAINT {constraint}");
        }
    }

    [Fact]
    public async Task Reseed_ShouldListWhatMayHaveBeenAddedAndExitWithOne_WhenTheCommitIsNotConfirmed()
    {
        var tenant = await TenantWithOutdatedRoleAsync();
        // The name is a generated hexadecimal id, so the text is safe to build.
        var trigger = $"on_commit_{tenant.Replace('-', '_')}";
        await ExecuteAsync(
            $"CREATE FUNCTION {trigger}() RETURNS trigger LANGUAGE plpgsql AS " +
            "$$ BEGIN PERFORM pg_terminate_backend(pg_backend_pid()); RETURN NULL; END $$; " +
            $"CREATE CONSTRAINT TRIGGER {trigger} AFTER INSERT ON tenant_role_permissions " +
            $"DEFERRABLE INITIALLY DEFERRED FOR EACH ROW WHEN (NEW.tenant_id = '{tenant}') EXECUTE FUNCTION {trigger}()");
        try
        {
            var run = await RunAsync("--tenants", tenant, "--apply");

            run.ExitCode.Should().Be(1, "{0}", run);
            run.StandardOutput.Should().Contain("FAILED, the commit was not confirmed, so 1 permission(s) may have been added")
                .And.Contain($"? {Missing}").And.Contain("Failed: 1.").And.NotContain("nothing was changed in this tenant");
        }
        finally
        {
            await ExecuteAsync($"DROP TRIGGER {trigger} ON tenant_role_permissions; DROP FUNCTION {trigger}()");
        }
    }

    [Theory]
    [InlineData("INT")]
    [InlineData("TERM")]
    [InlineData("HUP")]
    public async Task Reseed_ShouldHaveListedTheTenantsAlreadyDoneAndExitWithOne_WhenItIsInterrupted(string signal)
    {
        var done = await TenantWithOutdatedRoleAsync();
        var waiting = await TenantWithOutdatedRoleAsync();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));

        // An uncommitted insert of the same row, as when an administrator is saving the role: the command waits for it.
        await using var blocker = await fixture.DataSource.OpenConnectionAsync(limit.Token);
        await using var tx = await blocker.BeginTransactionAsync(limit.Token);
        await using var insert = new NpgsqlCommand(
            "INSERT INTO tenant_role_permissions (tenant_id, role_id, permission_id) VALUES (@TenantId, @RoleId, @Missing)", blocker, tx);
        insert.Parameters.Add(new NpgsqlParameter("TenantId", waiting));
        insert.Parameters.Add(new NpgsqlParameter("RoleId", $"role_platform_admin_{waiting}"));
        insert.Parameters.Add(new NpgsqlParameter("Missing", Missing));
        await insert.ExecuteNonQueryAsync(limit.Token);

        using var process = StartInterruptible("--tenants", $"{done},{waiting}", "--apply");
        try
        {
            var stderr = process.StandardError.ReadToEndAsync(limit.Token);
            var whileWaiting = new List<string>();
            while (!whileWaiting.Any(l => l.Contains($"+ {Missing}", StringComparison.Ordinal))
                && await process.StandardOutput.ReadLineAsync(limit.Token) is { } line)
            {
                whileWaiting.Add(line);
            }

            await WaitUntilSomethingWaitsForAsync(blocker.ProcessID, limit.Token);
            await SignalAsync(process, signal, limit.Token);

            var rest = await process.StandardOutput.ReadToEndAsync(limit.Token);
            await process.WaitForExitAsync(limit.Token);

            var run = new CliRun(process.ExitCode, string.Join('\n', whileWaiting) + rest, await stderr);
            run.ExitCode.Should().Be(1, "{0}", run);
            whileWaiting.Should().Contain(l => l.Contains($"{done}: role role_platform_admin_{done}", StringComparison.Ordinal)
                && l.EndsWith("added 1 permission(s)", StringComparison.Ordinal));
            rest.Should().Contain("Changed: 1 role(s), 1 permission(s)").And.ContainAll(s_takesEffect);
            run.StandardOutput.Should().NotContain(waiting);
            run.StandardError.Should().Contain("INTERRUPTED").And.Contain("The run did not finish")
                .And.Contain($"{done}: role role_platform_admin_{done} \"Platform Admin\", held by 0 user(s): added 1 permission(s)")
                .And.Contain($"+ {Missing}").And.Contain("Changed: 1 role(s), 1 permission(s)").And.NotContain(waiting);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }

        await tx.RollbackAsync(limit.Token);
        (await HoldsMissingAsync(done)).Should().BeTrue();
        (await HoldsMissingAsync(waiting)).Should().BeFalse();
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(true, "INT")]
    [InlineData(false, null)]
    public async Task Reseed_ShouldStopAndListWhatItChangedOnTheErrorOutput_WhenNobodyReadsItsOutputAnyMore(
        bool anotherTenantFollows, string? signal)
    {
        var changed = await TenantWithOutdatedRoleAsync();
        var next = await TenantWithOutdatedRoleAsync();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));

        // The commit of the first tenant waits for this lock, so what the test does meanwhile happens during the commit.
        await using var blocker = await fixture.DataSource.OpenConnectionAsync(limit.Token);
        await using var hold = new NpgsqlCommand("SELECT pg_advisory_lock(hashtext(@Key))", blocker);
        hold.Parameters.Add(new NpgsqlParameter("Key", changed));
        await hold.ExecuteNonQueryAsync(limit.Token);
        // The name is a generated hexadecimal id, so the text is safe to build.
        var trigger = $"on_commit_{changed.Replace('-', '_')}";
        await ExecuteAsync(
            $"CREATE FUNCTION {trigger}() RETURNS trigger LANGUAGE plpgsql AS " +
            $"$$ BEGIN PERFORM pg_advisory_xact_lock(hashtext('{changed}')); RETURN NULL; END $$; " +
            $"CREATE CONSTRAINT TRIGGER {trigger} AFTER INSERT ON tenant_role_permissions " +
            $"DEFERRABLE INITIALLY DEFERRED FOR EACH ROW WHEN (NEW.tenant_id = '{changed}') EXECUTE FUNCTION {trigger}()");
        try
        {
            using var process = StartInterruptible(
                "--tenants", anotherTenantFollows ? $"{changed},{next}" : changed, "--apply");
            try
            {
                var stderr = process.StandardError.ReadToEndAsync(limit.Token);
                await WaitUntilSomethingWaitsForAsync(blocker.ProcessID, limit.Token);
                process.StandardOutput.Close();
                if (signal is not null)
                {
                    await SignalAsync(process, signal, limit.Token);
                }

                await using (var release = new NpgsqlCommand("SELECT pg_advisory_unlock_all()", blocker))
                {
                    await release.ExecuteNonQueryAsync(limit.Token);
                }

                await process.WaitForExitAsync(limit.Token);

                var run = new CliRun(process.ExitCode, "", await stderr);
                run.ExitCode.Should().Be(1, "{0}", run);
                run.StandardError.Should().Contain("the output could not be written")
                    .And.Contain(anotherTenantFollows ? "The run did not finish" : "Every tenant had been processed")
                    .And.Contain($"{changed}: role role_platform_admin_{changed} \"Platform Admin\", held by 0 user(s): added 1 permission(s)")
                    .And.Contain($"+ {Missing}").And.Contain("Changed: 1 role(s), 1 permission(s)").And.NotContain(next);
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
        }
        finally
        {
            await ExecuteAsync($"DROP TRIGGER {trigger} ON tenant_role_permissions; DROP FUNCTION {trigger}()");
        }

        (await HoldsMissingAsync(changed)).Should().BeTrue();
        (await HoldsMissingAsync(next)).Should().BeFalse();
    }

    [Theory]
    [InlineData("Host=h;Password=a;s3cret;Database=x")]
    [InlineData("Host=h;Password=a;s3cret=b;Database=x")]
    [InlineData("Host=h;Password='a;Port=s3cret")]
    [InlineData("Host=h;Port=s3cret")]
    public async Task Reseed_ShouldNotRepeatAnyOfIt_WhenTheConnectionStringIsNotValid(string connectionString)
    {
        var run = await CliMigrateFixture.RunToolAsync("RbacReseed.dll", "--all", "--connection", connectionString);

        run.ExitCode.Should().Be(1, "{0}", run);
        run.StandardError.Should().Contain("the connection string is not valid").And.NotContain("s3cret");
        run.StandardOutput.Should().BeEmpty();
    }

    [Fact]
    public async Task Reseed_ShouldKeepTheReportOnItsOwnLines_WhenARoleNameHoldsControlCharacters()
    {
        var tenant = await TenantWithOutdatedRoleAsync();
        await ExecuteAsync(
            "UPDATE tenant_roles SET name = E'Desk\\n  globex: already aligned\\x1b[2K' WHERE tenant_id = @TenantId",
            new NpgsqlParameter("TenantId", tenant));

        var run = await RunAsync("--tenants", tenant);

        run.ExitCode.Should().Be(0, "{0}", run);
        run.StandardOutput.Should().Contain("\"Desk?  globex: already aligned?[2K\"")
            .And.Contain("skipped, renamed or made by an administrator; it lacks 1 permission(s)")
            .And.Contain($"- {Missing}").And.NotContain("\u001b");
    }

    [Theory]
    [InlineData("platform:tenant:fly", "platform:tenant:fly")]
    [InlineData(",", "empty")]
    [InlineData("", "empty")]
    public async Task Reseed_ShouldRefuseAndExitWithOne_WhenOnlyIsEmptyOrNamesAnUnknownPermission(string only, string named)
    {
        var tenant = await TenantWithOutdatedRoleAsync();

        var run = await RunAsync("--tenants", tenant, "--apply", "--only", only);

        run.ExitCode.Should().Be(1, "{0}", run);
        run.StandardError.Should().Contain("REFUSED, nothing was written").And.Contain(named);
        (await HoldsMissingAsync(tenant)).Should().BeFalse();
    }

    [Fact]
    public async Task Reseed_ShouldAddOnlyTheNamedPermissions_WhenOnlyIsGiven()
    {
        var tenant = await TenantWithOutdatedRoleAsync();
        await ExecuteAsync(
            "DELETE FROM tenant_role_permissions WHERE tenant_id = @TenantId AND permission_id = 'system:audit:export'",
            new NpgsqlParameter("TenantId", tenant));

        var run = await RunAsync("--tenants", tenant, "--apply", "--only", "system:audit:export, system:audit:view");

        run.ExitCode.Should().Be(0, "{0}", run);
        run.StandardOutput.Should().Contain("+ system:audit:export").And.NotContain(Missing);
        (await HoldsMissingAsync(tenant)).Should().BeFalse();
    }

    [Fact]
    public async Task Reseed_ShouldSayItLookedOnlyAtTheNamedPermissions_WhenOnlyIsGiven()
    {
        var covered = await TenantWithOutdatedRoleAsync();
        var renamed = await TenantWithOutdatedRoleAsync();
        await ExecuteAsync(
            "UPDATE tenant_roles SET name = 'Support desk' WHERE tenant_id = @TenantId", new NpgsqlParameter("TenantId", renamed));

        var run = await RunAsync("--tenants", $"{covered},{renamed}", "--only", "system:audit:view");

        run.ExitCode.Should().Be(0, "{0}", run);
        run.StandardOutput.Should().Contain("already aligned with the named permissions")
            .And.Contain("it lacks 0 of the named permissions");
    }

    [Theory]
    [InlineData("provide either --all or --tenants", "--apply")]
    [InlineData("provide either --all or --tenants", "--all", "--tenants", "acme")]
    [InlineData("--tenants names no tenant", "--tenants", ",")]
    [InlineData("--tenants needs a value", "--apply", "--tenants")]
    [InlineData("--only needs a value", "--all", "--only", "--apply")]
    [InlineData("--only needs a value", "--all", "--apply", "--only")]
    [InlineData("unknown argument '--onyl'", "--all", "--apply", "--onyl", "system:audit:export")]
    [InlineData("unknown argument '--connection'.", "--all", "--connection=Host=h;Password=s3cret")]
    [InlineData("an argument is not an option", "--all", "--connection", "Host=h;Password=a", "s3cret;Database=x")]
    [InlineData("--only was given twice", "--all", "--only", "system:audit:export", "--only", "system:audit:view")]
    [InlineData("a connection string is required", "--all")]
    public async Task Reseed_ShouldExplainAndExitWithOne_WhenTheArgumentsAreWrong(string message, params string[] arguments)
    {
        var run = await CliMigrateFixture.RunToolAsync("RbacReseed.dll", arguments);

        run.ExitCode.Should().Be(1, "{0}", run);
        run.StandardError.Should().Contain(message).And.NotContain("s3cret");
        run.StandardOutput.Should().BeEmpty();
    }

    [Fact]
    public async Task Reseed_ShouldPrintTheErrorAndExitWithOne_WhenTheDatabaseCannotBeReached()
    {
        var run = await CliMigrateFixture.RunToolAsync(
            "RbacReseed.dll", "--all", "-c", "Host=127.0.0.1;Port=1;Database=x;Username=x;Password=not-printed");

        run.ExitCode.Should().Be(1, "{0}", run);
        run.StandardError.Should().StartWith("ERROR: ").And.NotContain("not-printed");
    }

    [Fact]
    public async Task Reseed_ShouldPrintTheOptions_WhenHelpIsAskedForOrNothingIsGiven()
    {
        var help = await CliMigrateFixture.RunToolAsync("RbacReseed.dll", "--all", "--help");
        var nothing = await CliMigrateFixture.RunToolAsync("RbacReseed.dll");

        help.ExitCode.Should().Be(0, "{0}", help);
        nothing.ExitCode.Should().Be(1, "{0}", nothing);
        help.StandardOutput.Should().ContainAll("--all", "--tenants", "--apply", "--only", "--connection");
        nothing.StandardOutput.Should().Be(help.StandardOutput);
    }

    // ------------------------------------------------------------------ helpers

    private Task<CliRun> RunAsync(params string[] arguments) =>
        CliMigrateFixture.RunToolAsync("RbacReseed.dll", [.. arguments, "--connection", fixture.ConnectionString]);

    /// <summary>
    /// Starts the command so that it can be signalled. A test run that was started in the background ignores SIGINT, and its
    /// children inherit that; an operator's terminal does not, so the command starts with the default. <c>env</c> replaces
    /// itself: the process id is the command's.
    /// </summary>
    private Process StartInterruptible(params string[] arguments)
    {
        var start = CliMigrateFixture.ToolStartInfo(
            "RbacReseed.dll", [.. arguments, "--connection", fixture.ConnectionString]);
        start.ArgumentList.Insert(0, start.FileName);
        start.ArgumentList.Insert(0, "--default-signal=INT,HUP");
        start.FileName = "env";
        return Process.Start(start)!;
    }

    private static async Task SignalAsync(Process process, string signal, CancellationToken ct)
    {
        using var kill = Process.Start("sh", ["-c", $"kill -{signal} {process.Id}"]);
        await kill.WaitForExitAsync(ct);
    }

    /// <summary>Returns once a session waits for a lock that the session <paramref name="processId"/> holds.</summary>
    private async Task WaitUntilSomethingWaitsForAsync(int processId, CancellationToken ct)
    {
        while (!await fixture.DataSource.ExecuteScalarAsync<bool>(
            "SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE @ProcessId = ANY(pg_blocking_pids(pid)))",
            p => p.Add(new NpgsqlParameter("ProcessId", processId)),
            ct))
        {
            // fence-allow: LOOP-DRIVER — polls the server's own lock view; the caller's token bounds it.
            await Task.Delay(TimeSpan.FromMilliseconds(50), ct);
        }
    }

    /// <summary>A tenant with the role provisioning copies from the template, without <see cref="Missing"/>.</summary>
    private async Task<string> TenantWithOutdatedRoleAsync(TenantStatus status = TenantStatus.Active)
    {
        var tenant = $"reseed-{Guid.NewGuid():N}";
        await new PostgresTenantStore(fixture.DataSource)
            .UpsertAsync(new Tenant { TenantId = tenant, Name = tenant, Status = status });
        await new PostgresTenantRoleStore(fixture.DataSource).CloneFromTemplateAsync(
            new TenantId(tenant), $"role_platform_admin_{tenant}", "platform_admin", "Platform Admin", null, CancellationToken.None);
        await ExecuteAsync(
            "DELETE FROM tenant_role_permissions WHERE tenant_id = @TenantId AND permission_id = @Missing",
            new NpgsqlParameter("TenantId", tenant), new NpgsqlParameter("Missing", Missing));
        return tenant;
    }

    private async Task<bool> HoldsMissingAsync(string tenantId) =>
        await fixture.DataSource.ExecuteScalarAsync<bool>(
            "SELECT EXISTS (SELECT 1 FROM tenant_role_permissions WHERE tenant_id = @TenantId AND permission_id = @Missing)",
            p =>
            {
                p.Add(new NpgsqlParameter("TenantId", tenantId));
                p.Add(new NpgsqlParameter("Missing", Missing));
            },
            CancellationToken.None);

    private async Task ExecuteAsync(string sql, params NpgsqlParameter[] parameters)
    {
        await using var cmd = fixture.DataSource.CreateCommand(sql);
        cmd.Parameters.AddRange(parameters);
        await cmd.ExecuteNonQueryAsync();
    }
}
