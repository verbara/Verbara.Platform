using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute.ReturnsExtensions;
using NSubstitute;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Api.Tests.Logging;
using Verbara.Sdk;
using Verbara.Sdk.Ami.Connection;
using Verbara.Sdk.Ami.Responses;
using Verbara.Sdk.Live.Server;
using Verbara.Sdk.Sessions;
using Verbara.Sdk.Sessions.Manager;

namespace Verbara.Platform.Api.Tests.Voice.RescueDialOutcome;

/// <summary>
/// rescue-callback-follow-ups task 2.4 (design D6): <see cref="SessionRescueCallLiveness"/> asks Asterisk about the dialed
/// leg, and only a query that failed reads this pod's session, which never proves an answer. The answers the lab captured, of a leg that is up, gone
/// or not answered yet, are replayed as bytes through a real <see cref="AmiConnection"/>.
/// </summary>
public sealed class SessionRescueCallLivenessTests : IDisposable
{
    private const string Leg = "rescue-live-1";
    private const int QueryFailedEventId = 9202;

    /// <summary>Fails a test whose query nothing ended, instead of hanging it.</summary>
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(30);

    private readonly ICallSessionManager _sessions = Substitute.For<ICallSessionManager>();
    private readonly VerbaraServerPool _pool = new(Substitute.For<IAmiConnectionFactory>(), NullLoggerFactory.Instance);
    private readonly ReplayAmiConnection _ami = new();
    private readonly FakeTimeProvider _time = new();
    private readonly LogRecordCapture _logs = new();
    private readonly LoggerFactory _loggers;
    private readonly SessionRescueCallLiveness _sut;

    public SessionRescueCallLivenessTests()
    {
        _loggers = new LoggerFactory([_logs]);
        _sessions.GetByLinkedId(Arg.Any<string>()).ReturnsNull();
        _sut = new SessionRescueCallLiveness(_sessions, _pool, _time, _loggers.CreateLogger<SessionRescueCallLiveness>());
    }

    // ─── Asterisk's own bytes ─────────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("up", false, "Answered")]
    [InlineData("up", true, "Answered")]
    [InlineData("gone", false, "Gone")]
    [InlineData("gone", true, "Gone")]   // the session is stale: the gap that lost the outcome lost the hangup too
    public async Task GetCallStateAsync_ShouldFollowAsterisk_WhenItAnswersWithTheCapturedBytes(string moment, bool holdsSession, string expected)
    {
        var (frame, token) = Captured(moment);
        var peer = new ScriptedAmiPeer { AnswerGetVar = actionId => frame.Replace(token, actionId, StringComparison.Ordinal) };
        await using var connection = await ScriptedAmiPeer.ConnectAsync(peer);
        UsePrimary(connection);
        if (holdsSession)
            HoldLiveSession(Leg);

        (await _sut.GetCallStateAsync(Leg, Leg, CancellationToken.None)).ToString().Should().Be(expected);

        peer.GetVars.Should().ContainSingle().Which.Should().Contain("Channel", Leg).And.Contain("Variable", "CHANNEL(state)");
        _logs.Records.Should().BeEmpty("Asterisk answered");
        _sessions.DidNotReceiveWithAnyArgs().GetByLinkedId(default!);
    }

    public static TheoryData<string> UnansweredArms() => [.. LegStateCapture.UnansweredArms];

    // Task 0.8 (audit round 8, F1): a leg nobody answered, by what the carrier had sent. This pod holds a session that reached
    // the queue; an answer that fell through to it would log 9202 and read the session, and both are asserted absent.
    [Theory]
    [MemberData(nameof(UnansweredArms))]
    public async Task GetCallStateAsync_ShouldReadUnanswered_WhenAsteriskAnswersAboutALegNobodyAnswered(string arm)
    {
        (await AskReplayingAsync(LegStateCapture.Of(arm, "unanswered"))).Should().Be(RescueCallState.Unanswered);
    }

    [Theory]
    [InlineData("answered", "up", "Answered")]
    [InlineData("early183", "gone", "Gone")]
    [InlineData("busy", "gone", "Gone")]
    public async Task GetCallStateAsync_ShouldTellAnAnsweredLegFromAnEndedOne_WhenReplayingTheSameRun(string arm, string moment, string expected)
    {
        (await AskReplayingAsync(LegStateCapture.Of(arm, moment))).ToString().Should().Be(expected);
    }

    private async Task<RescueCallState> AskReplayingAsync(LegStateCapture captured)
    {
        await using var connection = await ScriptedAmiPeer.ConnectAsync(new ScriptedAmiPeer { AnswerGetVar = captured.FrameFor });
        UsePrimary(connection);
        HoldLiveSession(Leg);

        var state = await _sut.GetCallStateAsync(Leg, Leg, CancellationToken.None);

        _logs.Records.Should().BeEmpty("Asterisk answered");
        _sessions.DidNotReceiveWithAnyArgs().GetByLinkedId(default!);
        return state;
    }

    // Task 0.9: Asterisk's own refusal of a login without the 'call' and 'reporting' classes. It is not "No such channel", so it
    // says nothing about the leg: a session that has not ended leaves it undecided.
    [Theory]
    [InlineData(false, "Gone")]
    [InlineData(true, "Unanswered")]
    public async Task GetCallStateAsync_ShouldCountTheQueryAsFailed_WhenAsteriskRefusesTheLoginWithTheCapturedBytes(bool holdsSession, string expected)
    {
        await using var connection = await ScriptedAmiPeer.ConnectAsync(new ScriptedAmiPeer { AnswerGetVar = LegStateCapture.Refused.FrameFor });
        UsePrimary(connection);
        if (holdsSession)
            HoldLiveSession(Leg);

        (await _sut.GetCallStateAsync(null, Leg, CancellationToken.None)).ToString().Should().Be(expected);

        _logs.Records.Should().ContainSingle(r => r.EventId.Id == QueryFailedEventId)
            .Which.Message.Should().Contain("Permission denied", "the log names why Asterisk could not say");
    }

    [Fact] // synthetic: no lab run ever read an empty Value
    public async Task GetCallStateAsync_ShouldCountTheQueryAsFailed_WhenTheAnswerParsedByTheSdkNamesNoState()
    {
        var peer = new ScriptedAmiPeer
        {
            AnswerGetVar = static actionId => $"Response: Success\r\nActionID: {actionId}\r\nVariable: CHANNEL(state)\r\nValue: ",
        };
        await using var connection = await ScriptedAmiPeer.ConnectAsync(peer);
        UsePrimary(connection);

        (await _sut.GetCallStateAsync(null, Leg, CancellationToken.None)).Should().Be(RescueCallState.Gone);

        QueryFailures().Should().Be(1);
    }

    // rescue-callback-follow-ups, verify P2-2: only Up is a customer who answered; the leg of a late dial can still ring. The lab
    // read Up, Ringing and Down (above, as bytes); the other names are synthetic, and the rule does not depend on them.
    [Theory]
    [InlineData("Up", "Answered")]
    [InlineData(" up ", "Answered")]
    [InlineData("Ring", "Unanswered")]
    [InlineData("Busy", "Unanswered")]
    [InlineData("Rsrvd", "Unanswered")]
    [InlineData("Unknown (7)", "Unanswered")]
    public async Task GetCallStateAsync_ShouldBeAnsweredOnlyForUp_WhenAsteriskNamesAState(string state, string expected)
    {
        _ami.OnGetVar = _ => new GetVarResponse { Response = "Success", Value = state };
        UsePrimary(_ami);
        HoldLiveSession(Leg);

        (await _sut.GetCallStateAsync(Leg, Leg, CancellationToken.None)).ToString().Should().Be(expected);

        _logs.Records.Should().BeEmpty("Asterisk answered");
        _sessions.DidNotReceiveWithAnyArgs().GetByLinkedId(default!);
    }

    // ─── A failed query: one log line, then this pod's session ────────────────────────────────────────────────────

    public enum Failure { NoPrimary, Timeout, Transport, SdkBound, EmptyState, OtherRefusal }

    /// <summary>Every failure × a linked or unlinked row × this pod holds a live session of the call or not.</summary>
    public static TheoryData<Failure, bool, bool> EveryFailure()
    {
        var data = new TheoryData<Failure, bool, bool>();
        foreach (var failure in Enum.GetValues<Failure>())
        {
            data.Add(failure, true, true);
            data.Add(failure, true, false);
            data.Add(failure, false, true);
            data.Add(failure, false, false);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(EveryFailure))]
    public async Task GetCallStateAsync_ShouldLogOnceAndReadThisPodsSession_WhenTheQueryFailed(Failure failure, bool linked, bool holdsSession)
    {
        await using var connection = await FailAsync(failure);
        const string RowLink = "linked-elsewhere";
        if (holdsSession)
            HoldLiveSession(linked ? RowLink : Leg);

        var asked = _sut.GetCallStateAsync(linked ? RowLink : null, Leg, CancellationToken.None);
        if (failure == Failure.Timeout)
        {
            _time.Advance(SessionRescueCallLiveness.QueryTimeout - TimeSpan.FromMilliseconds(1));
            asked.IsCompleted.Should().BeFalse("Asterisk has 2 s to answer");
            _time.Advance(TimeSpan.FromMilliseconds(1));
        }

        (await asked.WaitAsync(HangGuard)).Should().Be(holdsSession ? RescueCallState.Unanswered : RescueCallState.Gone);

        QueryFailures().Should().Be(1);
        _logs.Records.Should().ContainSingle();
    }

    [Theory]
    [InlineData(CallSessionState.Created, "Unanswered")]      // an originated leg that rings stays Created in the Sdk
    [InlineData(CallSessionState.Dialing, "Unanswered")]
    [InlineData(CallSessionState.Ringing, "Unanswered")]
    [InlineData(CallSessionState.Queued, "Unanswered")]       // a session never proves an answer (task 0.9, flip rule (b))
    [InlineData(CallSessionState.Connected, "Unanswered")]
    [InlineData(CallSessionState.OnHold, "Unanswered")]
    [InlineData(CallSessionState.Transferring, "Unanswered")]
    [InlineData(CallSessionState.Conference, "Unanswered")]
    [InlineData(CallSessionState.Completed, "Gone")]
    [InlineData(CallSessionState.Failed, "Gone")]
    [InlineData(CallSessionState.TimedOut, "Gone")]
    public async Task GetCallStateAsync_ShouldFollowThisPodsSession_WhenTheQueryFailed(CallSessionState state, string expected)
    {
        HoldSession(Leg, state);

        (await _sut.GetCallStateAsync(Leg, Leg, CancellationToken.None)).ToString().Should().Be(expected);

        QueryFailures().Should().Be(1);
    }

    [Fact]
    public async Task GetCallStateAsync_ShouldThrowAndReadNoSession_WhenTheCallerCancels()
    {
        // The host stops while Asterisk is asked: that is no answer, and must not decide the attempt.
        await using var connection = await UseSilentPeerAsync();
        HoldLiveSession(Leg);
        using var stopping = new CancellationTokenSource();
        var asked = _sut.GetCallStateAsync(Leg, Leg, stopping.Token);

        await stopping.CancelAsync();

        await asked.WaitAsync(HangGuard).Invoking(t => t).Should().ThrowAsync<OperationCanceledException>();
        _logs.Records.Should().BeEmpty();
        _sessions.DidNotReceiveWithAnyArgs().GetByLinkedId(default!);
    }

    [Fact]
    public async Task GetCallStateAsync_ShouldLookTheConnectionUpOnEachQuery_WhenThePrimaryServerAppearsAfterConstruction()
    {
        // The host builds this service with no telephony configured; nothing is resolved until a deadline asks.
        (await _sut.GetCallStateAsync(null, Leg, CancellationToken.None)).Should().Be(RescueCallState.Gone);
        QueryFailures().Should().Be(1);

        _ami.OnGetVar = static _ => new GetVarResponse { Response = "Success", Value = "Up" };
        UsePrimary(_ami);

        (await _sut.GetCallStateAsync(null, Leg, CancellationToken.None)).Should().Be(RescueCallState.Answered);
        QueryFailures().Should().Be(1);
    }

    /// <summary>Makes the next queries end as <paramref name="failure"/> says; returns the connection to dispose, if any.</summary>
    private async Task<IAsyncDisposable?> FailAsync(Failure failure)
    {
        if (failure == Failure.NoPrimary)
            return null;
        if (failure == Failure.Timeout)
            return await UseSilentPeerAsync();

        _ami.OnGetVar = failure switch
        {
            Failure.Transport => static _ => throw new IOException("Broken pipe"),
            Failure.SdkBound => static _ => throw new TaskCanceledException(),   // a cancellation the caller did not ask for
            Failure.EmptyState => static _ => new GetVarResponse { Response = "Success", Value = "" },
            Failure.OtherRefusal => static _ => LegStateCapture.Refused.Response(),
            _ => throw new ArgumentOutOfRangeException(nameof(failure)),
        };
        UsePrimary(_ami);
        return null;
    }

    /// <summary>A real connection to a peer that never answers a <c>GetVar</c>.</summary>
    private async Task<AmiConnection> UseSilentPeerAsync()
    {
        var connection = await ScriptedAmiPeer.ConnectAsync(new ScriptedAmiPeer { AnswerGetVar = static _ => null });
        UsePrimary(connection);
        return connection;
    }

    private void UsePrimary(IAmiConnection connection) =>
        _pool.AddExistingServer("primary", new VerbaraServer(connection, NullLogger<VerbaraServer>.Instance));

    /// <summary>This pod holds a session of the call that reached the queue and has not ended.</summary>
    private void HoldLiveSession(string linkedId) => HoldSession(linkedId, CallSessionState.Queued);

    private void HoldSession(string linkedId, CallSessionState state)
    {
        var session = RescueReplayRig.Session("s-1", linkedId, state);
        _sessions.GetByLinkedId(linkedId).Returns(session);
    }

    private int QueryFailures() => _logs.Records.Count(r => r.EventId.Id == QueryFailedEventId);

    /// <summary>The captured answer of one moment, verbatim, and the ActionID it carries.</summary>
    private static (string Frame, string ActionId) Captured(string moment)
    {
        var path = Path.Join(AppContext.BaseDirectory, "Voice", "RescueDialOutcome", "Fixtures", "leg-state-getvar.v1.json");
        var node = JsonNode.Parse(File.ReadAllText(path))!["frames"]!.AsArray().Single(f => f!["moment"]!.GetValue<string>() == moment)!;
        return (node["frame"]!.GetValue<string>(), node["actionId"]!.GetValue<string>());
    }

    public void Dispose()
    {
        _loggers.Dispose();
        _logs.Dispose();
    }
}
