using Verbara.Sdk.Ami.Actions;
using Verbara.Sdk.Ami.Responses;
using Verbara.Sdk.Live.Server;
using Verbara.Sdk.Sessions;
using Verbara.Sdk.Sessions.Manager;

namespace Verbara.Platform.Api.Services;

/// <summary>
/// <see cref="IRescueCallLiveness"/> that asks Asterisk (rescue-callback-follow-ups, design D6): a <c>GetVar</c> of
/// <c>CHANNEL(state)</c> on the primary connection, whose <c>Channel</c> is the dialed leg's pre-assigned channel id
/// (Asterisk's channel lookup matches a uniqueid as well as a name). Its answer decides, whichever pod holds the call's
/// session: a state is up, "No such channel" is not up even when this pod still holds a session of the call that never ended
/// (the gap that lost the outcome can lose the hangup too).
/// </summary>
/// <remarks>
/// Any other answer (no primary server, no response within <see cref="QueryTimeout"/>, a transport error, another refusal, a
/// <c>Success</c> that names no state) says nothing about the leg: it is logged once and this pod's session decides, up while
/// it exists and has not ended (<c>Completed</c>, <c>Failed</c> or the legacy <c>TimedOut</c>, the ended set the session
/// manager uses). The connection is looked up on each query, never at construction, so a host with no telephony starts.
/// </remarks>
internal sealed partial class SessionRescueCallLiveness : IRescueCallLiveness
{
    /// <summary>How long Asterisk has to answer before the query counts as failed.</summary>
    internal static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(2);

    private const string ChannelStateVariable = "CHANNEL(state)";
    private const string NoSuchChannel = "No such channel";

    private readonly ICallSessionManager _sessions;
    private readonly VerbaraServerPool _pool;
    private readonly TimeProvider _time;
    private readonly ILogger<SessionRescueCallLiveness> _logger;

    public SessionRescueCallLiveness(
        ICallSessionManager sessions, VerbaraServerPool pool, TimeProvider time, ILogger<SessionRescueCallLiveness> logger)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(pool);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _sessions = sessions;
        _pool = pool;
        _time = time;
        _logger = logger;
    }

    public async Task<bool> IsCallUpAsync(string? linkedId, string channelId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channelId);
        return await AskAsteriskAsync(channelId, ct).ConfigureAwait(false)
            ?? HoldsLiveSession(string.IsNullOrEmpty(linkedId) ? channelId : linkedId);
    }

    /// <summary>Whether Asterisk reports the leg up, or <see langword="null"/> when the query failed (logged).</summary>
    private async Task<bool?> AskAsteriskAsync(string channelId, CancellationToken ct)
    {
        string failure;
        try
        {
            if (_pool.GetServer(AsteriskNodeIds.Primary) is not { } server)
            {
                failure = "no primary server is configured";
            }
            else
            {
                using var timeout = new CancellationTokenSource(QueryTimeout, _time);
                using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
                var response = await server.Connection.SendActionAsync<GetVarResponse>(
                    new GetVarAction { Channel = channelId, Variable = ChannelStateVariable }, bounded.Token).ConfigureAwait(false);
                if (string.Equals(response.Response, "Success", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrWhiteSpace(response.Value))
                        return true;
                    failure = "the answer names no state";
                }
                else if (string.Equals(response.Message?.Trim(), NoSuchChannel, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
                else
                {
                    failure = $"{response.Response}: {response.Message}";
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !ct.IsCancellationRequested)
        {
            failure = ex.Message;
        }

        LogQueryFailed(channelId, failure);
        return null;
    }

    private bool HoldsLiveSession(string linkedId) =>
        _sessions.GetByLinkedId(linkedId) is { } session
        && session.State is not (CallSessionState.Completed or CallSessionState.Failed or CallSessionState.TimedOut);

    [LoggerMessage(EventId = 9202, Level = LogLevel.Warning,
        Message = "[VOICE-RESCUE] Asterisk could not say whether the rescue call {ChannelId} is up ({Reason}); this replica's own session of the call decides")]
    private partial void LogQueryFailed(string channelId, string reason);
}
