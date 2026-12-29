using Verbara.Platform.Api.Services;
using Verbara.Platform.Core;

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

    /// <summary>Every entry rebuilt from a durable record, in order.</summary>
    public List<RescueDialEntry> Rebuilt { get; } = [];

    public bool RegisterFromRecord(TenantId tenant, EntityId originalId, IReadOnlyDictionary<string, string> metadata)
    {
        if (RescueDialEntry.FromRecord(tenant, originalId, metadata) is not { } entry
            || Tracking.Contains(entry.ActionId, StringComparer.Ordinal))
        {
            return false;
        }

        Registered.Add(entry);
        Rebuilt.Add(entry);
        return true;
    }

    /// <summary>It observes no outcome, so it never holds a decided one.</summary>
    public RescueDecidedOutcome? TryGetDecided(string actionId, DateTimeOffset now) => null;

    public IReadOnlyList<RescueDialEntry> ListUnappliedFailures() => [];
}
