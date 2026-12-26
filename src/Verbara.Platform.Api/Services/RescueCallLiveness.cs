using Verbara.Sdk.Sessions;
using Verbara.Sdk.Sessions.Manager;

namespace Verbara.Platform.Api.Services;

/// <summary>
/// <see cref="IRescueCallLiveness"/> over this pod's call sessions: a call is up while its session exists and has not
/// ended (<c>Completed</c>, <c>Failed</c> or the legacy <c>TimedOut</c>), the same ended set the session manager uses.
/// </summary>
internal sealed class SessionRescueCallLiveness(ICallSessionManager sessions) : IRescueCallLiveness
{
    public bool IsCallUp(string linkedId) =>
        !string.IsNullOrEmpty(linkedId)
        && sessions.GetByLinkedId(linkedId) is { } session
        && session.State is not (CallSessionState.Completed or CallSessionState.Failed or CallSessionState.TimedOut);
}
