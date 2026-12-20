using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Verbara.Platform.Api.Tests;

/// <summary>
/// Gives each Api test host a JWT key directory of its own (Platform issue #448). Without it every host built in
/// the test process falls back to <c>{ContentRoot}/data</c> (<c>Program.cs</c>, <c>Auth:KeyDirectory</c>), so
/// parallel hosts read and write one key file inside the source tree. A factory that sets
/// <c>Auth:KeyDirectory</c> itself keeps its value. The directories live under one per-process root in the system
/// temp directory, deleted when the test process exits.
/// </summary>
internal static class TestHostKeyDirectory
{
    internal const string SettingKey = "Auth:KeyDirectory";

    private static readonly string ProcessRoot =
        Path.Join(Path.GetTempPath(), $"verbara-api-test-keys-{Environment.ProcessId}");

    static TestHostKeyDirectory() => AppDomain.CurrentDomain.ProcessExit += (_, _) => DeleteProcessRoot();

    /// <summary>For a factory that configures its host in <c>CreateHost(IHostBuilder)</c>.</summary>
    internal static void UseOwnKeyDirectory(IHostBuilder builder) =>
        builder.ConfigureHostConfiguration(config =>
        {
            if (config.Build()[SettingKey] is null)
                config.AddInMemoryCollection([new KeyValuePair<string, string?>(SettingKey, NewDirectory())]);
        });

    /// <summary>For a factory that configures its host in <c>ConfigureWebHost(IWebHostBuilder)</c>.</summary>
    internal static void UseOwnKeyDirectory(IWebHostBuilder builder)
    {
        if (builder.GetSetting(SettingKey) is null)
            builder.UseSetting(SettingKey, NewDirectory());
    }

    private static string NewDirectory() => Path.Join(ProcessRoot, Guid.NewGuid().ToString("N"));

    private static void DeleteProcessRoot()
    {
        try
        {
            if (Directory.Exists(ProcessRoot))
                Directory.Delete(ProcessRoot, recursive: true);
        }
        catch (IOException)
        {
            // Best effort at process exit.
        }
        catch (UnauthorizedAccessException)
        {
            // Same.
        }
    }
}
