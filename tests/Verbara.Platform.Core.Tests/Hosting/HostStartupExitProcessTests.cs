using System.Diagnostics;

namespace Verbara.Platform.Core.Tests.Hosting;

/// <summary>
/// hosts-refused-start-exit-cleanly: the Realtime, mail and renderer hosts run as their own processes, the way their
/// containers run them. A start the host refuses, or any other failure before it serves, ends the process with exit
/// code 1, never by a signal (134 from <c>abort()</c>, or 139 when the process is PID 1). A configuration refusal
/// writes one line; any other failure is written in full. The Api's own cases are in the Api suite
/// (<c>ApiStartupExitProcessTests</c>).
/// </summary>
/// <remarks>
/// This project references the three hosts with <c>ReferenceOutputAssembly="false"</c>: the build puts each host's
/// output in its own <c>bin</c> folder, which these tests run from, and none of them is loaded here.
/// </remarks>
public sealed class HostStartupExitProcessTests
{
    // A port of 0 never collides; nothing here reaches the point of serving.
    private const string LoopbackAnyPort = "http://127.0.0.1:0";

    // TEST-NET-3 (RFC 5737): no machine owns it, so binding to it fails with "Cannot assign requested address".
    private const string UnassignableAddress = "http://203.0.113.7:0";

    // Port 1 on loopback: nothing listens, so the first connection fails at once.
    private const string UnreachablePostgres = "Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none;Timeout=3";

    [Fact]
    public async Task Main_ShouldExitOneWithOneLine_WhenRealtimeHasNoClusterConnectionString()
    {
        var run = await RunHostAsync("Verbara.Platform.Realtime", new Dictionary<string, string?>
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Production",
            ["ConnectionStrings__Cluster"] = null,
            ["ConnectionStrings__Postgres"] = null,
        });

        run.ExitCode.Should().Be(1, run.Describe());
        run.ErrorLines.Should().ContainSingle(run.Describe())
            .Which.Should().StartWith("Verbara.Platform.Realtime refused to start: ")
            .And.Contain("ConnectionStrings:Cluster");
        run.AllOutput.Should().NotContain("Unhandled exception")
            .And.NotContain("   at ", "a refusal is one line on either stream");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Main_ShouldExitOneWithOneLine_WhenRealtimeHasABlankClusterConnectionStringAndNoPostgres(string blank)
    {
        // A blank value is no connection string: the host refuses it as it refuses a missing one, instead of passing
        // it on to NpgsqlDataSource and failing later with "Value cannot be null. (Parameter 'Host')".
        var run = await RunHostAsync("Verbara.Platform.Realtime", new Dictionary<string, string?>
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Production",
            ["ConnectionStrings__Cluster"] = blank,
            ["ConnectionStrings__Postgres"] = null,
        });

        run.ExitCode.Should().Be(1, run.Describe());
        run.ErrorLines.Should().ContainSingle(run.Describe())
            .Which.Should().StartWith("Verbara.Platform.Realtime refused to start: ")
            .And.Contain("ConnectionStrings:Cluster");
        run.AllOutput.Should().NotContain("Unhandled exception")
            .And.NotContain("   at ", "a refusal is one line on either stream");
    }

    [Fact]
    public async Task Main_ShouldExitOneWithTheExceptionInFull_WhenRealtimeCannotReachPostgres()
    {
        var run = await RunHostAsync("Verbara.Platform.Realtime", new Dictionary<string, string?>
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Production",
            ["ConnectionStrings__Cluster"] = UnreachablePostgres,
        });

        run.ExitCode.Should().Be(1, run.Describe());
        run.StandardError.Should().StartWith("Verbara.Platform.Realtime failed to start: ", run.Describe())
            .And.Contain("   at ", "a failure that is not a refusal keeps its stack");
        run.AllOutput.Should().NotContain("Unhandled exception");
    }

    [Fact]
    public async Task Main_ShouldExitOneWithOneLine_WhenMailRefusesTheReplyMailboxSettings()
    {
        var run = await RunHostAsync("Verbara.Platform.Mail", new Dictionary<string, string?>
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Production",
            ["ConnectionStrings__Postgres"] = UnreachablePostgres,
            ["Imap__Enabled"] = "true",
        });

        run.ExitCode.Should().Be(1, run.Describe());
        run.ErrorLines.Should().ContainSingle(run.Describe())
            .Which.Should().StartWith("Verbara.Platform.Mail refused to start: ")
            .And.Contain("Imap:TokenSigningSecret");
        run.AllOutput.Should().NotContain("Unhandled exception");
        // The console logger writes to stdout: the host's own start log must not repeat the refusal with its stack.
        run.AllOutput.Should().NotContain("Hosting failed to start", run.Describe())
            .And.NotContain("   at ", "a refusal is one line on either stream");
    }

    [Fact]
    public async Task Main_ShouldExitOneWithOneLine_WhenMailHasTheReplyMailboxOnWithoutAPostgresConnectionString()
    {
        // Every reply-mailbox setting but the database the poller keeps its read position in.
        var run = await RunHostAsync("Verbara.Platform.Mail", new Dictionary<string, string?>
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Production",
            ["ConnectionStrings__Postgres"] = null,
            ["Imap__Enabled"] = "true",
            ["Imap__TokenSigningSecret"] = "host-startup-exit-process-tests-reply-secret",
            ["Imap__Mailboxes__0__TenantId"] = "tenant-1",
            ["Imap__Mailboxes__0__Host"] = "127.0.0.1",
            ["Imap__Mailboxes__0__Port"] = "1",
            ["Imap__Mailboxes__0__Username"] = "csat@example.test",
            ["Imap__Mailboxes__0__Password"] = "mailbox-password",
            ["CsatCapture__ApiBaseAddress"] = "http://platform-api:5001",
            ["Services__ServiceKey"] = "host-startup-exit-process-tests-service-key",
        });

        run.ExitCode.Should().Be(1, run.Describe());
        run.ErrorLines.Should().ContainSingle(run.Describe())
            .Which.Should().StartWith("Verbara.Platform.Mail refused to start: ")
            .And.Contain("ConnectionStrings__Postgres");
        run.AllOutput.Should().NotContain("Unhandled exception")
            .And.NotContain("Hosting failed to start", run.Describe())
            .And.NotContain("   at ", "a refusal is one line on either stream");
    }

    [Theory]
    [InlineData("Verbara.Platform.Mail")]
    [InlineData("Verbara.Platform.Renderer")]
    public async Task Main_ShouldExitOneWithTheExceptionInFull_WhenTheHostCannotBindItsAddress(string host)
    {
        var run = await RunHostAsync(host, new Dictionary<string, string?>
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Production",
            ["ASPNETCORE_URLS"] = UnassignableAddress,
            // The mail host resolves its token store at start; with a connection string it gets as far as the bind.
            ["ConnectionStrings__Postgres"] = UnreachablePostgres,
        });

        run.ExitCode.Should().Be(1, run.Describe());
        run.StandardError.Should().StartWith($"{host} failed to start: ", run.Describe())
            .And.Contain("   at ", "a failure that is not a refusal keeps its stack");
        run.AllOutput.Should().NotContain("Unhandled exception");
    }

    /// <summary>Runs the built <paramref name="host"/> with <paramref name="environment"/> (a null value unsets).</summary>
    private static async Task<HostRun> RunHostAsync(string host, IReadOnlyDictionary<string, string?> environment)
    {
        var dll = HostDll(host);
        File.Exists(dll).Should().BeTrue($"this project references {host}, so the build writes its output to {dll}");

        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(dll)!,
        };
        start.ArgumentList.Add(dll);
        start.Environment["ASPNETCORE_URLS"] = LoopbackAnyPort;
        start.Environment["DOTNET_ENVIRONMENT"] = null;
        foreach (var (key, value) in environment)
            start.Environment[key] = value;

        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        // The exit code is read only after this wait: both pipes can reach their end before the process is reaped,
        // and ExitCode then throws (host-startup-exit-follow-ups item 2, the widened-window control).
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            // A host that started serving must not outlive the test run.
            process.Kill(entireProcessTree: true);
            throw;
        }

        return new HostRun(process.ExitCode, await stdout, await stderr);
    }

    /// <summary>
    /// <c>src/&lt;host&gt;/bin/&lt;configuration&gt;/&lt;framework&gt;/&lt;host&gt;.dll</c>, read from this test's own output folder
    /// (<c>tests/&lt;project&gt;/bin/&lt;configuration&gt;/&lt;framework&gt;/</c>), so a Release run finds the Release host.
    /// </summary>
    private static string HostDll(string host)
    {
        var output = new DirectoryInfo(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
        var framework = output.Name;
        var configuration = output.Parent!.Name;
        var root = output;
        while (root is not null && !File.Exists(Path.Join(root.FullName, "Verbara.Platform.slnx")))
            root = root.Parent;
        root.Should().NotBeNull("the test runs from inside the repository");
        return Path.Join(root!.FullName, "src", host, "bin", configuration, framework, host + ".dll");
    }

    private sealed record HostRun(int ExitCode, string StandardOutput, string StandardError)
    {
        public string AllOutput => StandardOutput + StandardError;

        public IReadOnlyList<string> ErrorLines =>
            StandardError.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        public string Describe() =>
            $"exit {ExitCode}; stderr:\n{Tail(StandardError)}\nstdout:\n{Tail(StandardOutput)}";

        private static string Tail(string text) => text.Length <= 3000 ? text : text[^3000..];
    }
}
