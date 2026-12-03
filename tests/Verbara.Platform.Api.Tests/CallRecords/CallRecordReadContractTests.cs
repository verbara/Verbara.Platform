using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions.Execution;
using Verbara.Platform.Api.Serialization;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Pro.CallAnalytics.Domain;
using Verbara.Sdk.Pro.EventStore;
using Verbara.Sdk.Sessions;

namespace Verbara.Platform.Api.Tests.CallRecords;

/// <summary>
/// call-records-are-written-once, spec <c>call-record-read-contract</c>: the CDR list and detail answer the wire shapes of
/// the change's cross-repo fixtures (impact.yaml <c>fixtures:</c>, copied verbatim into <c>CallRecords/Fixtures/</c>), which
/// Platform.Web reads. Rows shaped like the fixtures are served by the real host, whose JSON options carry
/// <see cref="ApiJsonContext"/>, and each response is compared member by member: the same names, the same JSON types, and
/// the same absences (a null member is not written). A record's <c>sessionId</c> is its first event's Sdk session id, 32
/// lowercase hex characters usable unencoded in a path.
/// </summary>
public sealed partial class CallRecordReadContractTests
{
    private const string ListPath = "/api/v1/analytics/cdr";

    // The ids of the fixtures themselves, so the served rows carry exactly the values the console was written against.
    private const string AnsweredId = "c7a1f0e25b6d4c3e9a8f1e2d3c4b5a69";
    private const string UnansweredId = "0b9e4d217c3a4f58b6e192d4a7c0f3e8";
    private const string PartialId = "5d2a8c419e074b3fa1c67f80e2d94b15";
    private const string OlderId = "9e4b0c7d1a2f4e3b8c5d6a7f0e1b2c3d";
    private const string DispositionId = "3f6c2a9e8b1d4e7fa05c9d2b6e8f1a43";
    private const string RingId = "6b1d9f3a2e8c4705b9a4d1e7c3f2a816";

    private static readonly string[] PopulatedFixtures =
    [
        "cdr-list-response.v1.json",
        "cdr-list-response.partial.v1.json",
        "cdr-detail-response.v1.json",
        "cdr-detail-response.sparse.v1.json",
        "cdr-detail-response.partial.v1.json",
    ];

    private static readonly string[] DetailFixtures =
    [
        "cdr-detail-response.v1.json",
        "cdr-detail-response.sparse.v1.json",
        "cdr-detail-response.partial.v1.json",
    ];

    [GeneratedRegex("^[0-9a-f]{32}$")]
    private static partial Regex SdkSessionId();

    // ─── The list ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task ListCdr_ShouldMatchTheListFixture_WhenAPageHasAnAnsweredAndAnUnansweredCall()
    {
        await using var factory = new UnifiedPlatformApiFactory();
        using var client = factory.CreateAuthenticatedClient();
        var now = DateTimeOffset.UtcNow;
        await factory.CdrStore.UpsertAsync(AnsweredRow(AnsweredId, now.AddMinutes(-10)));
        await factory.CdrStore.UpsertAsync(UnansweredRow(UnansweredId, now.AddMinutes(-20)));
        await factory.CdrStore.UpsertAsync(UnansweredRow(OlderId, now.AddMinutes(-30)));
        await factory.QaStore.SaveAsync(ScoredAnalysis(AnsweredId));

        var body = await GetObjectAsync(client, $"{ListPath}?page=1&pageSize=2");

        var fixture = Fixture("cdr-list-response.v1.json");
        AssertSameShape(fixture, body);
        body["hasMore"]!.GetValue<bool>().Should().BeTrue("a third record lies past the page of two");
        body["page"]!.GetValue<int>().Should().Be(1);
        body["pageSize"]!.GetValue<int>().Should().Be(2);
        SessionIdsOf(body).Should().Equal(AnsweredId, UnansweredId);
        AssertEverySessionIdIsAnSdkSessionId(body);
    }

    [Fact]
    public async Task ListCdr_ShouldEqualTheEmptyFixture_WhenTheTenantHasNoRecord()
    {
        await using var factory = new UnifiedPlatformApiFactory();
        using var client = factory.CreateAuthenticatedClient();

        var body = await GetObjectAsync(client, ListPath);

        JsonNode.DeepEquals(body, Fixture("cdr-list-response.empty.v1.json")).Should().BeTrue(
            $"an empty list is the empty fixture exactly, not an error and not another shape; got {body.ToJsonString()}");
    }

    [Fact]
    public async Task ListCdr_ShouldMatchThePartialListFixture_WhenTheRecordIsPartial()
    {
        await using var factory = new UnifiedPlatformApiFactory();
        using var client = factory.CreateAuthenticatedClient();
        await factory.CdrStore.UpsertAsync(AnsweredRow(PartialId, DateTimeOffset.UtcNow.AddMinutes(-10), partial: true));
        await factory.QaStore.SaveAsync(ScoredAnalysis(PartialId));

        var body = await GetObjectAsync(client, ListPath);

        AssertSameShape(Fixture("cdr-list-response.partial.v1.json"), body);
        body["data"]![0]!["isPartial"]!.GetValue<bool>().Should().BeTrue();
        AssertEverySessionIdIsAnSdkSessionId(body);
    }

    // ─── The detail ───────────────────────────────────────────────────────────

    [Fact]
    public async Task GetCdrDetail_ShouldMatchTheDetailFixture_WhenTheCallWasAnsweredTransferredScoredAndRecorded()
    {
        await using var factory = new UnifiedPlatformApiFactory();
        using var client = factory.CreateAuthenticatedClient();
        await factory.CdrStore.UpsertAsync(AnsweredRow(AnsweredId, DateTimeOffset.UtcNow.AddMinutes(-10)));
        await factory.QaStore.SaveAsync(ScoredAnalysis(AnsweredId));

        var body = await GetObjectAsync(client, $"{ListPath}/{AnsweredId}");

        AssertSameShape(Fixture("cdr-detail-response.v1.json"), body);
        TimelineEvents(body).Should().Equal("started", "answered", "transferred", "ended");
        AssertEverySessionIdIsAnSdkSessionId(body);
        AssertStreamUrlCarriesTheSessionId(body, AnsweredId);
    }

    [Fact]
    public async Task GetCdrDetail_ShouldMatchTheSparseFixture_WhenTheCallWasUnansweredUnscoredAndUnrecorded()
    {
        await using var factory = new UnifiedPlatformApiFactory();
        using var client = factory.CreateAuthenticatedClient();
        await factory.CdrStore.UpsertAsync(UnansweredRow(UnansweredId, DateTimeOffset.UtcNow.AddMinutes(-10)));

        var body = await GetObjectAsync(client, $"{ListPath}/{UnansweredId}");

        AssertSameShape(Fixture("cdr-detail-response.sparse.v1.json"), body);
        body["transferCount"]!.GetValue<int>().Should().Be(0);
        body["hasTranscript"]!.GetValue<bool>().Should().BeFalse();
        TimelineEvents(body).Should().Equal("started", "ended");
        AssertEverySessionIdIsAnSdkSessionId(body);
    }

    [Fact]
    public async Task GetCdrDetail_ShouldMatchThePartialDetailFixture_WhenTheRecordIsPartial()
    {
        await using var factory = new UnifiedPlatformApiFactory();
        using var client = factory.CreateAuthenticatedClient();
        await factory.CdrStore.UpsertAsync(AnsweredRow(PartialId, DateTimeOffset.UtcNow.AddMinutes(-10), partial: true));
        await factory.QaStore.SaveAsync(ScoredAnalysis(PartialId));

        var body = await GetObjectAsync(client, $"{ListPath}/{PartialId}");

        AssertSameShape(Fixture("cdr-detail-response.partial.v1.json"), body);
        body["cdr"]!["isPartial"]!.GetValue<bool>().Should().BeTrue();
        body["cdr"]!["holdCount"]!.GetValue<int>().Should().Be(2);
        AssertEverySessionIdIsAnSdkSessionId(body);
        AssertStreamUrlCarriesTheSessionId(body, PartialId);
    }

    [Fact]
    public async Task GetCdrDetail_ShouldAnswer404WithNoBody_WhenTheTenantHasNoSuchRecord()
    {
        await using var factory = new UnifiedPlatformApiFactory();
        using var client = factory.CreateAuthenticatedClient();
        await factory.CdrStore.UpsertAsync(AnsweredRow(AnsweredId, DateTimeOffset.UtcNow.AddMinutes(-10)));

        using var response = await client.GetAsync($"{ListPath}/{UnansweredId}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await response.Content.ReadAsByteArrayAsync()).Should().BeEmpty("a missing record answers 404 with no body");
    }

    // ─── The disposition, value by value ──────────────────────────────────────
    //
    // sdk-2-11-0-pin-cascade L3 (spec call-record-read-contract, "A CDR row's disposition SHALL follow its hangup cause
    // first and its final state second"). The fixture tests above compare shape only, so these read the label itself,
    // through the list, the detail's cdr and the detail's ended event, with exact equality.

    [Theory]
    [InlineData(CallSessionState.Failed, HangupCause.UserBusy, "BUSY")]
    [InlineData(CallSessionState.Failed, HangupCause.NoAnswer, "NO ANSWER")]
    [InlineData(CallSessionState.Failed, HangupCause.NoUserResponse, "NO ANSWER")]
    public async Task ListAndDetailCdr_ShouldLabelTheRowByItsCause_WhenAFailedRowsCauseSaysBusyOrNoAnswer(
        CallSessionState finalState, HangupCause hangupCause, string expected)
    {
        await AssertDispositionAsync(
            DispositionRow(finalState, hangupCause), expected,
            $"the cause is read first in every final state, so {finalState} with cause {(int)hangupCause} is {expected}");
    }

    [Theory]
    [InlineData("P-1", CallSessionState.Completed, HangupCause.UserBusy, "BUSY")]
    [InlineData("P-2", CallSessionState.Completed, HangupCause.NoUserResponse, "NO ANSWER")]
    [InlineData("P-3", CallSessionState.Completed, HangupCause.NoAnswer, "NO ANSWER")]
    [InlineData("P-4", CallSessionState.Completed, HangupCause.CallRejected, "ANSWERED")]
    [InlineData("P-5", CallSessionState.Completed, null, "ANSWERED")]
    [InlineData("P-6", CallSessionState.Failed, null, "FAILED")]
    [InlineData("P-7", CallSessionState.Failed, HangupCause.NormalClearing, "FAILED")]
    [InlineData("P-8", CallSessionState.Created, null, "OTHER")]
    [InlineData("P-9", CallSessionState.Created, HangupCause.UserBusy, "BUSY")]
    public async Task ListAndDetailCdr_ShouldKeepTheRowsLabel_WhenTheRowIsOneTheRequirementNames(
        string pin, CallSessionState finalState, HangupCause? hangupCause, string expected)
    {
        await AssertDispositionAsync(
            DispositionRow(finalState, hangupCause), expected,
            $"{pin}: {finalState} with cause {(hangupCause is { } c ? ((int)c).ToString(CultureInfo.InvariantCulture) : "none")} is {expected}");
    }

    [Fact]
    public async Task ListAndDetailCdr_ShouldLabelTheAnsweredFixtureRowAnswered_WhenItIsCompletedWithANormalClearing()
    {
        await AssertDispositionAsync(
            AnsweredRow(AnsweredId, DateTimeOffset.UtcNow.AddMinutes(-10)), "ANSWERED",
            "E-1: the fixture's answered row (cause 16, Completed) is ANSWERED, as cdr-list-response.v1.json and cdr-detail-response.v1.json carry it");
    }

    [Fact]
    public async Task ListAndDetailCdr_ShouldLabelTheUnansweredFixtureRowNoAnswer_WhenItsCauseIsNoAnswerInStateZero()
    {
        await AssertDispositionAsync(
            UnansweredRow(UnansweredId, DateTimeOffset.UtcNow.AddMinutes(-10)), "NO ANSWER",
            "E-2: the fixture's unanswered row (cause 19, state 0) is NO ANSWER, as cdr-list-response.v1.json and cdr-detail-response.sparse.v1.json carry it");
    }

    // ─── The ring time, value by value ────────────────────────────────────────
    //
    // sdk-2-11-0-pin-cascade L4 (spec call-record-read-contract, "A CDR row's ringDurationMs SHALL subtract the wait of the
    // call's first connection, or be absent"). The fixture tests above compare shape only, so these read the number itself,
    // through the list and the detail's cdr, with exact equality.

    [Fact]
    public async Task ListAndDetailCdr_ShouldSubtractTheFirstWait_WhenTheRowCarriesIt()
    {
        await AssertRingDurationAsync(
            RingRow(waitTimeMs: 30000, firstWaitKnown: true, firstWaitTimeMs: 1000), 2000,
            "the first connection waited 1 s of the 3 s before the answer; the anchor visit's 30 s wait is not the first wait");
    }

    [Fact]
    public async Task ListAndDetailCdr_ShouldOmitTheRingTime_WhenANewerRowRecordedNoFirstWait()
    {
        await AssertNoRingDurationAsync(
            RingRow(waitTimeMs: 1000, firstWaitKnown: true, firstWaitTimeMs: null),
            "a row written with the first-wait field in place but no first wait has no known ring time, and its WaitTimeMs is not subtracted in its place");
    }

    [Fact]
    public async Task ListAndDetailCdr_ShouldClampTheRingTimeAtZero_WhenTheFirstWaitIsLongerThanTheTimeToAnswer()
    {
        await AssertRingDurationAsync(
            RingRow(waitTimeMs: 1000, firstWaitKnown: true, firstWaitTimeMs: 5000), 0,
            "a first wait of 5 s is longer than the 3 s before the answer, so the ring time is clamped at 0");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ListAndDetailCdr_ShouldKeepTheFixtureRowsRingTime_WhenTheRowWasWrittenBeforeTheFirstWaitField(bool partial)
    {
        await AssertRingDurationAsync(
            AnsweredRow(partial ? PartialId : AnsweredId, DateTimeOffset.UtcNow.AddMinutes(-10), partial), 1428,
            $"R-1 ({(partial ? "partial" : "plain")}): the fixture's answered row, written before the field, subtracts its WaitTimeMs (7638 - 6210), as the fixtures carry it");
    }

    [Fact]
    public async Task ListAndDetailCdr_ShouldSubtractTheStoredWait_WhenTheRowWasWrittenBeforeTheFirstWaitField()
    {
        await AssertRingDurationAsync(
            RingRow(waitTimeMs: 1000, firstWaitKnown: false, firstWaitTimeMs: null), 2000,
            "R-2: a row written before the field stored its first wait as WaitTimeMs, so 3000 - 1000, as before the cascade");
    }

    [Fact]
    public async Task ListAndDetailCdr_ShouldOmitTheRingTime_WhenTheCallWasNeverAnswered()
    {
        await AssertNoRingDurationAsync(
            UnansweredRow(UnansweredId, DateTimeOffset.UtcNow.AddMinutes(-10)),
            "R-3: the fixture's unanswered row has no ConnectedAt, so no ring time");
    }

    // ─── Through ApiJsonContext itself ────────────────────────────────────────

    [Fact]
    public void ApiJsonContext_ShouldRoundTripEveryFixtureUnchanged_WhenItReadsAndWritesTheCdrDtos()
    {
        foreach (var name in new[] { "cdr-list-response.v1.json", "cdr-list-response.empty.v1.json", "cdr-list-response.partial.v1.json" })
        {
            var fixture = Fixture(name);
            var dto = JsonSerializer.Deserialize(fixture.ToJsonString(), ApiJsonContext.Default.PagedDataResponseCdrRowDto)!;
            var written = JsonNode.Parse(JsonSerializer.Serialize(dto, ApiJsonContext.Default.PagedDataResponseCdrRowDto))!;
            JsonNode.DeepEquals(written, fixture).Should().BeTrue(
                $"{name} is exactly what ApiJsonContext writes for its DTO; got {written.ToJsonString()}");
        }

        foreach (var name in DetailFixtures)
        {
            var fixture = Fixture(name);
            var dto = JsonSerializer.Deserialize(fixture.ToJsonString(), ApiJsonContext.Default.CdrDetailDto)!;
            var written = JsonNode.Parse(JsonSerializer.Serialize(dto, ApiJsonContext.Default.CdrDetailDto))!;
            JsonNode.DeepEquals(written, fixture).Should().BeTrue(
                $"{name} is exactly what ApiJsonContext writes for its DTO; got {written.ToJsonString()}");
        }
    }

    // ─── The fixture files themselves ─────────────────────────────────────────

    [Fact]
    public void Fixtures_ShouldCarryOnlySdkSessionIds_AndEachDetailsRecordingShouldBeNamedByItsSessionId()
    {
        foreach (var name in PopulatedFixtures)
        {
            var ids = SessionIdNodes(Fixture(name)).Select(n => n.GetValue<string>()).ToList();
            ids.Should().NotBeEmpty($"{name} is a populated fixture");
            ids.Should().OnlyContain(id => SdkSessionId().IsMatch(id),
                $"every sessionId in {name} is an Sdk session id, 32 lowercase hex characters");
        }

        foreach (var name in DetailFixtures)
        {
            var detail = Fixture(name);
            var sessionId = detail["cdr"]!["sessionId"]!.GetValue<string>();
            if (detail["recordingName"] is { } recordingName)
            {
                Path.GetFileNameWithoutExtension(recordingName.GetValue<string>()).Should().Be(sessionId,
                    $"{name}'s recordingName stem is its sessionId");
                AssertStreamUrlCarriesTheSessionId(detail, sessionId);
            }
            else
            {
                detail.ContainsKey("recordingStreamUrl").Should().BeFalse($"{name} has no recording, so no stream link");
            }
        }
    }

    // ─── Rows shaped like the fixtures ────────────────────────────────────────

    private static CompletedSessionRow AnsweredRow(string sessionId, DateTimeOffset startedAt, bool partial = false) => new()
    {
        IsPartial = partial,
        PartialCause = partial ? "leader_change" : null,
        TenantId = UnifiedPlatformApiFactory.TestTenantId,
        SessionId = sessionId,
        LinkedSessionId = "1730732531.42",
        ServerId = "server-1",
        Direction = 0,
        CallerIdNum = "55502520001",
        Extension = "800",
        QueueName = "support",
        AgentId = "agent-1001",
        StartedAt = startedAt,
        ConnectedAt = startedAt.AddMilliseconds(7638),
        CompletedAt = startedAt.AddMilliseconds(82422),
        DurationMs = 82422,
        TalkTimeMs = 74784,
        WaitTimeMs = 6210,
        HoldTimeMs = 0,
        HoldCount = (short)(partial ? 2 : 0),
        HangupCause = 16,
        FinalState = 8,
        TransferredTo = "1002",
        TransferType = 1,
        TransferCount = 1,
        HangupSource = 1,
        WrapUpDurationMs = 15000,
        RecordingName = $"{sessionId}.wav",
        Metadata = new Dictionary<string, string> { ["x-lab-tag"] = "sample" },
        CreatedAt = startedAt,
    };

    private static CompletedSessionRow UnansweredRow(string sessionId, DateTimeOffset startedAt) => new()
    {
        TenantId = UnifiedPlatformApiFactory.TestTenantId,
        SessionId = sessionId,
        ServerId = "server-1",
        Direction = 0,
        CallerIdNum = "55502520002",
        QueueName = "support",
        StartedAt = startedAt,
        CompletedAt = startedAt.AddMilliseconds(30005),
        DurationMs = 30005,
        WaitTimeMs = 30005,
        HoldTimeMs = 0,
        HangupCause = 19,
        FinalState = 0,
        CreatedAt = startedAt,
    };

    // A row built like UnansweredRow, with the final state and the cause under test.
    private static CompletedSessionRow DispositionRow(CallSessionState finalState, HangupCause? hangupCause)
    {
        var row = UnansweredRow(DispositionId, DateTimeOffset.UtcNow.AddMinutes(-10));
        row.FinalState = (int)finalState;
        row.HangupCause = (int?)hangupCause;
        return row;
    }

    // A row built like AnsweredRow, answered 3 s after it started, with the waits and the first-wait marker under test.
    private static CompletedSessionRow RingRow(long? waitTimeMs, bool firstWaitKnown, long? firstWaitTimeMs)
    {
        var row = AnsweredRow(RingId, DateTimeOffset.UtcNow.AddMinutes(-10));
        row.ConnectedAt = row.StartedAt.AddMilliseconds(3000);
        row.WaitTimeMs = waitTimeMs;
        row.FirstWaitKnown = firstWaitKnown;
        row.FirstWaitTimeMs = firstWaitTimeMs;
        return row;
    }

    private static CallAnalysisResult ScoredAnalysis(string sessionId) => new()
    {
        SessionId = sessionId,
        TenantId = UnifiedPlatformApiFactory.TestTenantId,
        AnalyzedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
        ProcessingTime = TimeSpan.FromSeconds(2),
        QualityScore = new QaResult { TotalScore = 87.5, MaxPossibleScore = 100, Items = [] },
        Sentiment = new SentimentResult
        {
            OverallScore = 0.7f,
            OverallLabel = SentimentLabel.Positive,
            StartLabel = SentimentLabel.Neutral,
            EndLabel = SentimentLabel.Positive,
            Trend = SentimentTrend.Improving,
        },
        Summary = new CallSummary
        {
            Reason = "Billing question",
            Outcome = "Resolved",
            Narrative = "The caller asked about an invoice; the agent explained the charge.",
        },
        Metrics = new ConversationMetrics
        {
            AgentTalkRatio = 0.6,
            TotalAgentTalk = TimeSpan.FromSeconds(45),
            TotalCallerTalk = TimeSpan.FromSeconds(30),
            LongestAgentMonologue = TimeSpan.FromSeconds(20),
            LongestCallerMonologue = TimeSpan.FromSeconds(15),
            AgentTurnCount = 6,
            CallerTurnCount = 5,
            SilenceCount = 1,
            TotalSilence = TimeSpan.FromSeconds(3),
            InterruptionCount = 0,
        },
    };

    // ─── Comparison ───────────────────────────────────────────────────────────

    private static JsonObject Fixture(string name) =>
        JsonNode.Parse(File.ReadAllText(Path.Join(AppContext.BaseDirectory, "CallRecords", "Fixtures", name)))!.AsObject();

    private static async Task<JsonObject> GetObjectAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, text);
        return JsonNode.Parse(text)!.AsObject();
    }

    /// <summary>
    /// Asserts that <paramref name="actual"/> has exactly the members of <paramref name="expected"/> (so a renamed member,
    /// a member written as null and a member the fixture omits all fail), each with the fixture's JSON type; objects are
    /// compared the same way, and arrays element by element with the same length. Values are not compared: a timestamp
    /// differs by nature.
    /// </summary>
    private static void AssertSameShape(JsonNode expected, JsonNode? actual, string path = "$")
    {
        actual.Should().NotBeNull($"{path} is written");
        actual!.GetValueKind().Should().Be(expected.GetValueKind(), $"{path} keeps the fixture's JSON type");
        switch (expected)
        {
            case JsonObject wantObject:
                var got = actual.AsObject();
                got.Select(kv => kv.Key).Should().BeEquivalentTo(
                    wantObject.Select(kv => kv.Key), $"{path} has exactly the fixture's members");
                foreach (var (name, want) in wantObject)
                {
                    want.Should().NotBeNull($"{path}.{name}: a fixture never writes a null member");
                    AssertSameShape(want!, got[name], $"{path}.{name}");
                }

                break;
            case JsonArray wantArray:
                var gotArray = actual.AsArray();
                gotArray.Count.Should().Be(wantArray.Count, $"{path} has the fixture's number of elements");
                for (var i = 0; i < wantArray.Count; i++)
                {
                    AssertSameShape(wantArray[i]!, gotArray[i], $"{path}[{i}]");
                }

                break;
        }
    }

    // Serves the one row, then reads its disposition through the list element, the detail's cdr and the detail's ended
    // event, each with exact equality.
    private static async Task AssertDispositionAsync(CompletedSessionRow row, string expected, string because)
    {
        await using var factory = new UnifiedPlatformApiFactory();
        using var client = factory.CreateAuthenticatedClient();
        await factory.CdrStore.UpsertAsync(row);

        var list = await GetObjectAsync(client, ListPath);
        var detail = await GetObjectAsync(client, $"{ListPath}/{row.SessionId}");

        var listed = list["data"]!.AsArray().Single(r => r!["sessionId"]!.GetValue<string>() == row.SessionId)!;
        var ended = detail["timeline"]!.AsArray().Single(e => e!["event"]!.GetValue<string>() == "ended")!;
        using var scope = new AssertionScope();
        listed["disposition"]!.GetValue<string>().Should().Be(expected, $"through the list, {because}");
        detail["cdr"]!["disposition"]!.GetValue<string>().Should().Be(expected, $"through the detail's cdr, {because}");
        ended["detail"]!.GetValue<string>().Should().Be(expected, $"through the detail's ended event, {because}");
    }

    // Serves the one row, then reads its ringDurationMs through the list element and the detail's cdr, each with exact
    // equality; a missing member reads as null and fails.
    private static async Task AssertRingDurationAsync(CompletedSessionRow row, long expected, string because)
    {
        var (listed, cdr) = await RingDurationReadsAsync(row);
        using var scope = new AssertionScope();
        (listed["ringDurationMs"]?.GetValue<long>()).Should().Be(expected, $"through the list, {because}");
        (cdr["ringDurationMs"]?.GetValue<long>()).Should().Be(expected, $"through the detail's cdr, {because}");
    }

    // Serves the one row, then asserts that neither the list element nor the detail's cdr writes a ringDurationMs member.
    private static async Task AssertNoRingDurationAsync(CompletedSessionRow row, string because)
    {
        var (listed, cdr) = await RingDurationReadsAsync(row);
        using var scope = new AssertionScope();
        listed.ContainsKey("ringDurationMs").Should().BeFalse(
            $"through the list, {because}; it wrote {listed["ringDurationMs"]?.ToJsonString() ?? "nothing"}");
        cdr.ContainsKey("ringDurationMs").Should().BeFalse(
            $"through the detail's cdr, {because}; it wrote {cdr["ringDurationMs"]?.ToJsonString() ?? "nothing"}");
    }

    private static async Task<(JsonObject Listed, JsonObject Cdr)> RingDurationReadsAsync(CompletedSessionRow row)
    {
        await using var factory = new UnifiedPlatformApiFactory();
        using var client = factory.CreateAuthenticatedClient();
        await factory.CdrStore.UpsertAsync(row);

        var list = await GetObjectAsync(client, ListPath);
        var detail = await GetObjectAsync(client, $"{ListPath}/{row.SessionId}");

        var listed = list["data"]!.AsArray().Single(r => r!["sessionId"]!.GetValue<string>() == row.SessionId)!.AsObject();
        return (listed, detail["cdr"]!.AsObject());
    }

    private static List<string> SessionIdsOf(JsonObject list) =>
        list["data"]!.AsArray().Select(r => r!["sessionId"]!.GetValue<string>()).ToList();

    private static List<string> TimelineEvents(JsonObject detail) =>
        detail["timeline"]!.AsArray().Select(e => e!["event"]!.GetValue<string>()).ToList();

    private static IEnumerable<JsonNode> SessionIdNodes(JsonObject body) =>
        body["data"] is JsonArray rows
            ? rows.Select(r => r!["sessionId"]!)
            : [body["cdr"]!["sessionId"]!];

    private static void AssertEverySessionIdIsAnSdkSessionId(JsonObject body)
    {
        var ids = SessionIdNodes(body).Select(n => n.GetValue<string>()).ToList();
        ids.Should().NotBeEmpty();
        ids.Should().OnlyContain(id => SdkSessionId().IsMatch(id),
            "a record's sessionId is its first event's Sdk session id, 32 lowercase hex characters, never a composite id");
    }

    private static void AssertStreamUrlCarriesTheSessionId(JsonObject detail, string sessionId)
    {
        var url = detail["recordingStreamUrl"]!.GetValue<string>();
        url.Should().NotContain("#", "the stream link carries no fragment");
        url.Should().NotContain("?", "the stream link carries no query string");
        var segments = url.Split('/');
        segments.Should().HaveCountGreaterThanOrEqualTo(2);
        segments[^1].Should().Be("stream");
        segments[^2].Should().Be(sessionId, "the stream link carries the record's sessionId unencoded as a path segment");
        Uri.EscapeDataString(segments[^2]).Should().Be(segments[^2], "the sessionId needs no encoding in a path");
    }
}
