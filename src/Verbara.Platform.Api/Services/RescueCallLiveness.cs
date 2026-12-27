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
/// session: <c>Up</c> is answered, any other state is a leg nobody answered yet (a dial that left late can still ring), and
/// "No such channel" is gone even when this pod still holds a session of the call that never ended (the gap that lost the
/// outcome can lose the hangup too).
/// </summary>
/// <remarks>
/// Any other answer (no primary server, no response within <see cref="QueryTimeout"/>, a transport error, another refusal, a
/// <c>Success</c> that names no state) says nothing about the leg: it is logged once and this pod's session decides. No
/// session, or one that ended (<c>Completed</c>, <c>Failed</c> or the legacy <c>TimedOut</c>, the ended set the session
/// manager uses), is gone; <c>Created</c>, <c>Dialing</c> or <c>Ringing</c> is unanswered (an originated leg that rings stays
/// <c>Created</c>); any later state is answered, because the dialplan runs only after the answer. The connection is looked up on each query, never at construction, so a host with no telephony starts.
/// </remarks>
internal sealed partial class SessionRescueCallLiveness : IRescueCallLiveness
{
    /// <summary>How long Asterisk has to answer before the query counts as failed.</summary>
    internal static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(2);

    private const string ChannelStateVariable = "CHANNEL(state)";
    private const string AnsweredState = "Up";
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

    public async Task<RescueCallState> GetCallStateAsync(string? linkedId, string channelId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channelId);
        return await AskAsteriskAsync(channelId, ct).ConfigureAwait(false)
            ?? StateOfSession(string.IsNullOrEmpty(linkedId) ? channelId : linkedId);
    }

    /// <summary>What Asterisk reports of the leg, or <see langword="null"/> when the query failed (logged).</summary>
    private async Task<RescueCallState?> AskAsteriskAsync(string channelId, CancellationToken ct)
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
                    {
                        return string.Equals(response.Value.Trim(), AnsweredState, StringComparison.OrdinalIgnoreCase)
                            ? RescueCallState.Answered
                            : RescueCallState.Unanswered;
                    }

                    failure = "the answer names no state";
                }
                else if (string.Equals(response.Message?.Trim(), NoSuchChannel, StringComparison.OrdinalIgnoreCase))
                {
                    return RescueCallState.Gone;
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

    private RescueCallState StateOfSession(string linkedId) =>
        _sessions.GetByLinkedId(linkedId)?.State switch
        {
            null or CallSessionState.Completed or CallSessionState.Failed or CallSessionState.TimedOut => RescueCallState.Gone,
            CallSessionState.Created or CallSessionState.Dialing or CallSessionState.Ringing => RescueCallState.Unanswered,
            _ => RescueCallState.Answered,
        };

    [LoggerMessage(EventId = 9202, Level = LogLevel.Warning,
        Message = "[VOICE-RESCUE] Asterisk could not say whether the rescue call {ChannelId} was answered ({Reason}); this replica's own session of the call decides")]
    private partial void LogQueryFailed(string channelId, string reason);
}
