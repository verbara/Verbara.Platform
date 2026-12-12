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
        // value is not a refusal: the test host passes host settings as arguments, where null arrives as "".)
        foreach (var name in new[] { "ConnectionStrings__Cluster", "ConnectionStrings__Postgres" })
            Environment.GetEnvironmentVariable(name).Should().BeNull(because: $"{name} in the environment would let the host start");
        using var factory = new WebApplicationFactory<Program>();

        var start = () => factory.Server;

        var thrown = start.Should().Throw<Exception>(because: "a test host must still see why the host refused to start").Which;
        Messages(thrown).Should().Contain(m => m.Contains("ConnectionStrings:Cluster (or :Postgres fallback) is required", StringComparison.Ordinal));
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
