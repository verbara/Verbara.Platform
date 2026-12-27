using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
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
/// leg, and only a query that failed lets this pod's session decide. The two answers the lab captured are replayed as bytes
/// through a real <see cref="AmiConnection"/>.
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
        _sessions.GetByLinkedId(Arg.Any<string>()).Returns((CallSession?)null);
        _sut = new SessionRescueCallLiveness(_sessions, _pool, _time, _loggers.CreateLogger<SessionRescueCallLiveness>());
    }

    // ─── Asterisk's own bytes ─────────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("up", false, true)]
    [InlineData("up", true, true)]
    [InlineData("gone", false, false)]
    [InlineData("gone", true, false)]   // the session is stale: the gap that lost the outcome lost the hangup too
    public async Task IsCallUpAsync_ShouldFollowAsterisk_WhenItAnswersWithTheCapturedBytes(string moment, bool holdsSession, bool expected)
    {
        var (frame, token) = Captured(moment);
        var peer = new ScriptedAmiPeer { AnswerGetVar = actionId => frame.Replace(token, actionId, StringComparison.Ordinal) };
        await using var connection = await ScriptedAmiPeer.ConnectAsync(peer);
        UsePrimary(connection);
        if (holdsSession)
            HoldLiveSession(Leg);

        (await _sut.IsCallUpAsync(Leg, Leg, CancellationToken.None)).Should().Be(expected);

        peer.GetVars.Should().ContainSingle().Which.Should().Contain("Channel", Leg).And.Contain("Variable", "CHANNEL(state)");
        _logs.Records.Should().BeEmpty("Asterisk answered");
        _sessions.DidNotReceiveWithAnyArgs().GetByLinkedId(default!);
    }

    [Theory] // not captured: the empty Value that the probe's reading names, and a state other than Up
    [InlineData("Response: Success\r\nActionID: {0}\r\nVariable: CHANNEL(state)\r\nValue: ", false, 1)]
    [InlineData("Response: Success\r\nActionID: {0}\r\nVariable: CHANNEL(state)\r\nValue: Ringing", true, 0)]
    [InlineData("Response: Error\r\nActionID: {0}\r\nMessage: Permission denied", false, 1)]
    public async Task IsCallUpAsync_ShouldReadOnlyANamedStateAsUp_WhenTheAnswerIsParsedByTheSdk(string frame, bool expected, int logged)
    {
        var peer = new ScriptedAmiPeer { AnswerGetVar = actionId => frame.Replace("{0}", actionId, StringComparison.Ordinal) };
        await using var connection = await ScriptedAmiPeer.ConnectAsync(peer);
        UsePrimary(connection);

        (await _sut.IsCallUpAsync(null, Leg, CancellationToken.None)).Should().Be(expected);

        QueryFailures().Should().Be(logged);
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
    public async Task IsCallUpAsync_ShouldLogOnceAndReadThisPodsSession_WhenTheQueryFailed(Failure failure, bool linked, bool holdsSession)
    {
        await using var connection = await FailAsync(failure);
        const string RowLink = "linked-elsewhere";
        if (holdsSession)
            HoldLiveSession(linked ? RowLink : Leg);

        var asked = _sut.IsCallUpAsync(linked ? RowLink : null, Leg, CancellationToken.None);
        if (failure == Failure.Timeout)
        {
            _time.Advance(SessionRescueCallLiveness.QueryTimeout - TimeSpan.FromMilliseconds(1));
            asked.IsCompleted.Should().BeFalse("Asterisk has 2 s to answer");
            _time.Advance(TimeSpan.FromMilliseconds(1));
        }

        (await asked.WaitAsync(HangGuard)).Should().Be(holdsSession);

        QueryFailures().Should().Be(1);
        _logs.Records.Should().ContainSingle();
    }

    [Theory]
    [InlineData(CallSessionState.Completed)]
    [InlineData(CallSessionState.Failed)]
    [InlineData(CallSessionState.TimedOut)]
    public async Task IsCallUpAsync_ShouldBeNotUp_WhenTheQueryFailedAndThisPodsSessionEnded(CallSessionState state)
    {
        var ended = RescueReplayRig.Session("s-1", Leg);
        SetState(ended, state);                               // the session manager's own write; its setter is internal to the Sdk
        _sessions.GetByLinkedId(Leg).Returns(ended);

        (await _sut.IsCallUpAsync(Leg, Leg, CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task IsCallUpAsync_ShouldThrowAndReadNoSession_WhenTheCallerCancels()
    {
        // The host stops while Asterisk is asked: that is no answer, and must not decide the attempt.
        await using var connection = await UseSilentPeerAsync();
        HoldLiveSession(Leg);
        using var stopping = new CancellationTokenSource();
        var asked = _sut.IsCallUpAsync(Leg, Leg, stopping.Token);

        await stopping.CancelAsync();

        await asked.WaitAsync(HangGuard).Invoking(t => t).Should().ThrowAsync<OperationCanceledException>();
        _logs.Records.Should().BeEmpty();
        _sessions.DidNotReceiveWithAnyArgs().GetByLinkedId(default!);
    }

    [Fact]
    public async Task IsCallUpAsync_ShouldLookTheConnectionUpOnEachQuery_WhenThePrimaryServerAppearsAfterConstruction()
    {
        // The host builds this service with no telephony configured; nothing is resolved until a deadline asks.
        (await _sut.IsCallUpAsync(null, Leg, CancellationToken.None)).Should().BeFalse();
        QueryFailures().Should().Be(1);

        _ami.OnGetVar = static _ => new GetVarResponse { Response = "Success", Value = "Up" };
        UsePrimary(_ami);

        (await _sut.IsCallUpAsync(null, Leg, CancellationToken.None)).Should().BeTrue();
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
            Failure.OtherRefusal => static _ => new GetVarResponse { Response = "Error", Message = "Permission denied" },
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

    private void HoldLiveSession(string linkedId)
    {
        var session = RescueReplayRig.Session("s-1", linkedId);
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

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_State")]
    private static extern void SetState(CallSession session, CallSessionState state);

    public void Dispose()
    {
        _loggers.Dispose();
        _logs.Dispose();
    }
}
