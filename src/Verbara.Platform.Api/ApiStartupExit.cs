using System.Reflection;
using Verbara.Platform.Core.Hosting;

namespace Verbara.Platform.Api;

/// <summary>
/// The Api's binding of <see cref="HostStartupExit"/> (api-startup-refusal-exits-cleanly): its host name and its own
/// assembly. The behaviour, shared with the Realtime, mail and renderer hosts, lives in
/// <see cref="HostStartupExit"/>; the configuration refusals throw <see cref="StartupRefusalException"/>.
/// </summary>
internal static class ApiStartupExit
{
    /// <summary>The name the Api's start-failure line begins with.</summary>
    public const string HostName = "Verbara.Platform.Api";

    /// <summary>The exit code of a start that failed before the host served.</summary>
    public const int ExitCode = HostStartupExit.ExitCode;

    /// <summary>Whether the Api is this process's entry (false under a test host, so a start failure escapes).</summary>
    public static bool IsProcessEntry => HostStartupExit.IsProcessEntry(typeof(ApiStartupExit).Assembly);

    /// <summary>Whether <paramref name="entryAssembly"/> is the Api's own assembly.</summary>
    public static bool IsEntry(Assembly? entryAssembly) =>
        HostStartupExit.IsEntry(entryAssembly, typeof(ApiStartupExit).Assembly);

    /// <summary>Whether <paramref name="exception"/> is a configuration refusal (<see cref="HostStartupExit.IsRefusal"/>).</summary>
    public static bool IsRefusal(Exception exception) => HostStartupExit.IsRefusal(exception);

    /// <summary>Writes <paramref name="exception"/> as the Api's start failure and returns <see cref="ExitCode"/>.</summary>
    public static int Report(Exception exception, TextWriter error) =>
        HostStartupExit.Report(HostName, exception, error);
}
