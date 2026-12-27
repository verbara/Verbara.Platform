using Verbara.Sdk.Live.Server;
using Verbara.Sdk.Sessions;
using Verbara.Sdk.Sessions.Manager;

namespace Verbara.Platform.Api.Services;

/// <summary>
/// <see cref="IRescueCallLiveness"/> over this pod's call sessions: a call is up while its session exists and has not
/// ended (<c>Completed</c>, <c>Failed</c> or the legacy <c>TimedOut</c>), the same ended set the session manager uses.
/// </summary>
/// <remarks>
/// The server pool, the clock and the logger are accepted but not read yet: they are what the Asterisk query of
/// rescue-callback-follow-ups task 2.4 (design D6) needs, so its red-first tests compile against today's pod-local rule.
/// </remarks>
internal sealed class SessionRescueCallLiveness : IRescueCallLiveness
{
    private readonly ICallSessionManager _sessions;

    public SessionRescueCallLiveness(
        ICallSessionManager sessions, VerbaraServerPool pool, TimeProvider time, ILogger<SessionRescueCallLiveness> logger)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(pool);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _sessions = sessions;
    }

    public Task<bool> IsCallUpAsync(string? linkedId, string channelId, CancellationToken ct) =>
        Task.FromResult(
            !string.IsNullOrEmpty(linkedId)
            && _sessions.GetByLinkedId(linkedId) is { } session
            && session.State is not (CallSessionState.Completed or CallSessionState.Failed or CallSessionState.TimedOut));
}
