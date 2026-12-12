using System.Diagnostics;

namespace Verbara.Platform.Api.Tests;

/// <summary>
/// api-startup-refusal-exits-cleanly: the built Api run as its own process, the way a container runs it. A start the
/// Api refuses, or any other failure before the host serves, ends the process with exit code 1, never by a signal
/// (134 from <c>abort()</c>, or 139 when the process is PID 1). A configuration refusal writes one line; any other
/// failure is written in full.
/// </summary>
public sealed class ApiStartupExitProcessTests : IClassFixture<Routing.SkillCatalogDurabilityLiveDbTests.PostgresContainer>
{
    private readonly Routing.SkillCatalogDurabilityLiveDbTests.PostgresContainer _postgres;

    public ApiStartupExitProcessTests(Routing.SkillCatalogDurabilityLiveDbTests.PostgresContainer postgres) =>
        _postgres = postgres;

    [Fact]
    public async Task Main_ShouldExitOneWithOneLine_WhenProductionHasNoPostgresConnectionString()
    {
        var run = await RunApiAsync(new Dictionary<string, string>
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Production",
            ["ConnectionStrings__Postgres"] = "",
        });

        run.ExitCode.Should().Be(1, run.Describe());
        run.ErrorLines.Should().ContainSingle(run.Describe())
            .Which.Should().StartWith("Verbara.Platform.Api refused to start: ")
            .And.Contain("ConnectionStrings:Postgres");
        run.AllOutput.Should().NotContain("Unhandled exception")
            .And.NotContain("   at ", "a refusal is one line on either stream");
    }

    [Fact]
    public async Task Main_ShouldExitOneWithOneLine_WhenAnOptionFailsItsStartValidation()
    {
        // A Production host that passes every check before the build, so the failure comes from StartAsync.
        var connectionString = await _postgres.CreateDatabaseAsync();
        var internalPort = FreeTcpPort();
        var run = await RunApiAsync(new Dictionary<string, string>
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Production",
            ["ConnectionStrings__Postgres"] = connectionString,
            ["ASPNETCORE_URLS"] = $"http://127.0.0.1:0;http://0.0.0.0:{internalPort}",
            ["Services__InternalPort"] = internalPort.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["Services__ServiceKey"] = Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)),
            ["CORS_ORIGINS"] = "http://localhost",
            ["InboundRouting__LastAgent__WindowHours"] = "not-a-number",
        });

        run.ExitCode.Should().Be(1, run.Describe());
        run.ErrorLines.Should().ContainSingle(run.Describe())
            .Which.Should().StartWith("Verbara.Platform.Api refused to start: ")
            .And.Contain("InboundRouting:LastAgent:WindowHours");
        run.AllOutput.Should().NotContain("Unhandled exception");
        // The console logger writes to stdout: the host's own start log must not repeat the refusal with its stack.
        run.AllOutput.Should().NotContain("Hosting failed to start", run.Describe())
            .And.NotContain("   at ", "a refusal is one line on either stream");
    }

    [Fact]
    public async Task Main_ShouldExitOneWithOneLine_WhenWhatsAppBaseUrlIsRefused()
    {
        // hosts-refused-start-exit-cleanly: the case of the aot-startup-failure-exit-code backlog stub (v2.28.0 lab).
        var run = await RunApiAsync(new Dictionary<string, string>
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Production",
            ["WhatsApp__BaseUrl"] = "http://remote-host",
        });

        run.ExitCode.Should().Be(1, run.Describe());
        run.ErrorLines.Should().ContainSingle(run.Describe())
            .Which.Should().StartWith("Verbara.Platform.Api refused to start: ")
            .And.Contain("WhatsApp:BaseUrl");
        run.AllOutput.Should().NotContain("Unhandled exception")
            .And.NotContain("   at ", "a refusal is one line on either stream");
    }

    [Fact]
    public async Task Main_ShouldExitOneWithTheExceptionInFull_WhenPostgresCannotBeReached()
    {
        var run = await RunApiAsync(new Dictionary<string, string>
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Production",
            // Port 1 on loopback: nothing listens, so the first migration fails at once.
            ["ConnectionStrings__Postgres"] = "Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none;Timeout=3",
        });

        run.ExitCode.Should().Be(1, run.Describe());
        run.StandardError.Should().StartWith("Verbara.Platform.Api failed to start: ", run.Describe())
            .And.Contain("   at ", "a failure that is not a refusal keeps its stack");
        run.AllOutput.Should().NotContain("Unhandled exception");
    }

    private static int FreeTcpPort()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>Runs the built Api with <paramref name="environment"/> on top of a fixed base and returns the result.</summary>
    private static async Task<ApiRun> RunApiAsync(IReadOnlyDictionary<string, string> environment)
    {
        var api = Path.Join(AppContext.BaseDirectory, "Verbara.Platform.Api.dll");
        File.Exists(api).Should().BeTrue("the test project references the Api, so its build output carries it");

        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = AppContext.BaseDirectory,
        };
        start.ArgumentList.Add(api);
        // A port of 0 never collides; nothing here reaches the point of serving.
        start.Environment["ASPNETCORE_URLS"] = "http://127.0.0.1:0";
        start.Environment["DOTNET_ENVIRONMENT"] = null;
        start.Environment["Asterisk__Ami__Hostname"] = "";
        foreach (var (key, value) in environment)
            start.Environment[key] = value;

        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            // A hung Api must not outlive the test run.
            process.Kill(entireProcessTree: true);
            throw;
        }

        return new ApiRun(process.ExitCode, await stdout, await stderr);
    }

    private sealed record ApiRun(int ExitCode, string StandardOutput, string StandardError)
    {
        public string AllOutput => StandardOutput + StandardError;

        public IReadOnlyList<string> ErrorLines =>
            StandardError.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        public string Describe() =>
            $"exit {ExitCode}; stderr:\n{Tail(StandardError)}\nstdout:\n{Tail(StandardOutput)}";

        private static string Tail(string text) => text.Length <= 3000 ? text : text[^3000..];
    }
}
