using Verbara.Platform.Api.Services;

namespace Verbara.Platform.Api.Tests.Services;

/// <summary>
/// A recording <see cref="IRescueDialRegistry"/> for the originator's tests: it registers the entry, then runs the send,
/// and records every <see cref="Forget"/>.
/// </summary>
internal sealed class RecordingRescueDialRegistry : IRescueDialRegistry
{
    /// <summary>Every entry registered, in order.</summary>
    public List<RescueDialEntry> Registered { get; } = [];

    /// <summary>Every action id forgotten, in order.</summary>
    public List<string> Forgotten { get; } = [];

    /// <summary>The action ids registered and not forgotten.</summary>
    public IReadOnlyList<string> Tracking =>
        [.. Registered.Select(e => e.ActionId).Where(id => !Forgotten.Contains(id, StringComparer.Ordinal))];

    public Task<TResult> DialAsync<TResult>(RescueDialEntry entry, Func<CancellationToken, Task<TResult>> send, CancellationToken ct)
    {
        Registered.Add(entry);
        return send(ct);
    }

    public void Forget(string actionId) => Forgotten.Add(actionId);
}
