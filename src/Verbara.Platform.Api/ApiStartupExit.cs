using System.Reflection;
using Microsoft.Extensions.Options;

namespace Verbara.Platform.Api;

/// <summary>
/// A start the Api refuses because of its configuration: the composition root's own checks (the production check, the
/// DataProtection connection string, the Redis stores multi-replica operation requires). A subtype of
/// <see cref="InvalidOperationException"/>, so code and tests that expect that type keep working.
/// </summary>
public sealed class StartupRefusalException : InvalidOperationException
{
    /// <summary>Creates the refusal; <paramref name="message"/> names the setting and what to do.</summary>
    public StartupRefusalException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the refusal with an empty message; prefer <see cref="StartupRefusalException(string)"/>.</summary>
    public StartupRefusalException()
    {
    }

    /// <summary>Creates the refusal with the exception that caused it.</summary>
    public StartupRefusalException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// How the Api's process ends when it fails before its host serves (api-startup-refusal-exits-cleanly): exit code
/// <see cref="ExitCode"/>, the code <see cref="InternalListenerPolicy.StopUnlessBound"/> sets for a started host,
/// never a signal. Left unhandled, the exception makes .NET call <c>abort()</c>: exit 134, or 139 when the process is
/// PID 1 in a container.
/// </summary>
internal static class ApiStartupExit
{
    /// <summary>The exit code of a start that failed before the host served.</summary>
    public const int ExitCode = 1;

    /// <summary>The start of the one line a configuration refusal writes.</summary>
    public const string RefusedPrefix = "Verbara.Platform.Api refused to start: ";

    /// <summary>The start of what any other failure before the host serves writes, followed by the exception.</summary>
    public const string FailedPrefix = "Verbara.Platform.Api failed to start: ";

    /// <summary>
    /// Whether the Api is this process's entry. A test host (<c>WebApplicationFactory</c>) runs the entry point by
    /// reflection from its own process and expects a start failure to escape, so Program.cs catches only when true.
    /// </summary>
    public static bool IsProcessEntry => IsEntry(Assembly.GetEntryAssembly());

    /// <summary>Whether <paramref name="entryAssembly"/> is the Api's own assembly.</summary>
    public static bool IsEntry(Assembly? entryAssembly) => entryAssembly == typeof(ApiStartupExit).Assembly;

    /// <summary>
    /// Whether <paramref name="exception"/> is a configuration refusal: a <see cref="StartupRefusalException"/>, an
    /// <see cref="OptionsValidationException"/> from an option validated at start (<c>ValidateOnStart</c>), or an
    /// <see cref="AggregateException"/> the host raises when several options fail, each of them a refusal.
    /// </summary>
    public static bool IsRefusal(Exception exception) => exception switch
    {
        StartupRefusalException or OptionsValidationException => true,
        AggregateException { InnerExceptions.Count: > 0 } aggregate => aggregate.InnerExceptions.All(IsRefusal),
        _ => false,
    };

    /// <summary>
    /// Writes <paramref name="exception"/> to <paramref name="error"/> and returns <see cref="ExitCode"/>. A refusal is one
    /// line, its message's line breaks folded into spaces; anything else is written in full, stack included, because it
    /// may be a defect rather than a setting.
    /// </summary>
    public static int Report(Exception exception, TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(exception);
        ArgumentNullException.ThrowIfNull(error);
        if (IsRefusal(exception))
            error.WriteLine(RefusedPrefix + RefusalText(exception));
        else
            error.WriteLine(FailedPrefix + exception);
        error.Flush();
        return ExitCode;
    }

    /// <summary>The reasons of a refusal on one line; an aggregate gives each inner reason, in order.</summary>
    private static string RefusalText(Exception exception) => exception is AggregateException aggregate
        ? string.Join(' ', aggregate.InnerExceptions.Select(RefusalText))
        : OneLine(exception.Message);

    /// <summary><paramref name="text"/> on one line: each line trimmed, empty ones dropped, joined by a space.</summary>
    public static string OneLine(string text) =>
        string.Join(' ', (text ?? string.Empty).Split(
            ['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
}
