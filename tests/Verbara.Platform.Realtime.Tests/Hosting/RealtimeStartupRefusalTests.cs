using Microsoft.Extensions.Configuration;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Verbara.Platform.Realtime.Tests.Hosting;

/// <summary>
/// Program.cs turns a refused start into exit 1 and one line only when it is the process's entry point
/// (<c>HostStartupExit.IsProcessEntry</c>, hosts-refused-start-exit-cleanly). Under a test host it is not, so the
/// refusal must still escape the entry point to the factory that starts it: without the filter the entry point would
/// swallow it, return 1, and the factory would see a host that never built instead of the reason.
/// </summary>
public sealed class RealtimeStartupRefusalTests
{
    [Fact]
    public void Start_ShouldThrowTheRefusalToTheTestHost_WhenNoClusterOrPostgresConnectionStringIsSet()
    {
        // No appsettings file ships with the host, so with none set in the environment neither string exists. (A blank
        // value is refused the same way, below: the test host passes host settings as arguments, where null arrives as "".)
        foreach (var name in new[] { "ConnectionStrings__Cluster", "ConnectionStrings__Postgres" })
            Environment.GetEnvironmentVariable(name).Should().BeNull(because: $"{name} in the environment would let the host start");
        using var factory = new WebApplicationFactory<Program>();

        var start = () => factory.Server;

        var thrown = start.Should().Throw<Exception>(because: "a test host must still see why the host refused to start").Which;
        Messages(thrown).Should().Contain(m => m.Contains("ConnectionStrings:Cluster (or :Postgres fallback) is required", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Start_ShouldThrowTheRefusalToTheTestHost_WhenTheClusterConnectionStringIsBlankAndNoPostgresIsSet(string blank)
    {
        Environment.GetEnvironmentVariable("ConnectionStrings__Postgres").Should().BeNull(
            because: "ConnectionStrings__Postgres in the environment would let the host start");
        using var factory = new BlankClusterFactory(blank);

        var start = () => factory.Server;

        var thrown = start.Should().Throw<Exception>(because: "a blank connection string is no connection string").Which;
        Messages(thrown).Should().Contain(m => m.Contains("ConnectionStrings:Cluster (or :Postgres fallback) is required", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(null, "Host=postgres-fallback", "Host=postgres-fallback")]
    [InlineData("", "Host=postgres-fallback", "Host=postgres-fallback")]
    [InlineData("   ", "Host=postgres-fallback", "Host=postgres-fallback")]
    [InlineData("Host=cluster", "Host=postgres-fallback", "Host=cluster")]
    [InlineData("Host=cluster", null, "Host=cluster")]
    [InlineData(null, null, null)]
    [InlineData("  ", "", null)]
    public void ClusterConnectionString_ShouldTreatABlankValueAsMissing_WhenItChoosesTheConnection(
        string? cluster, string? postgres, string? expected)
    {
        var configuration = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Cluster"] = cluster,
                ["ConnectionStrings:Postgres"] = postgres,
            })
            .Build();

        RealtimeClusterConnection.Find(configuration).Should().Be(expected);
    }

    /// <summary>The real host with <c>ConnectionStrings:Cluster</c> set to a blank value and nothing else.</summary>
    private sealed class BlankClusterFactory(string blank) : WebApplicationFactory<Program>
    {
        protected override Microsoft.Extensions.Hosting.IHost CreateHost(Microsoft.Extensions.Hosting.IHostBuilder builder)
        {
            // Host configuration reaches the entry point as arguments, so Program.cs sees it while composing.
            builder.ConfigureHostConfiguration(config => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Cluster"] = blank,
            }));
            return base.CreateHost(builder);
        }
    }

    private static IEnumerable<string> Messages(Exception thrown)
    {
        for (Exception? e = thrown; e is not null; e = e.InnerException)
        {
            yield return e.Message;
            if (e is AggregateException aggregate)
                foreach (var inner in aggregate.InnerExceptions)
                    yield return inner.Message;
        }
    }
}
