using Microsoft.Extensions.Logging;

namespace Verbara.Platform.Channels.WhatsApp.Tests;

/// <summary>Keeps the rendered line and the structured values of every record.</summary>
internal sealed class RecordingLogger<T> : ILogger<T>
{
    public List<string> Messages { get; } = [];

    /// <summary>Each structured value, as <c>Name=value</c>.</summary>
    public List<string> StateValues { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        Messages.Add(formatter(state, exception));
        if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
            StateValues.AddRange(pairs.Select(pair => $"{pair.Key}={pair.Value}"));
    }
}
