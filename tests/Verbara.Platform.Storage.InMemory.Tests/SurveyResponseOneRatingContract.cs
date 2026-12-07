using Verbara.Platform.Core;
using Verbara.Platform.Surveys;

namespace Verbara.Platform.Storage.TestSupport;

/// <summary>
/// csat-reaches-the-customer task 2.7 (design D-one-rating, Platform #703; audit round 1, F5), run against every
/// response store: at most one CSAT rating per (tenant, conversation, survey, channel) on all four survey channels.
/// The first capture is kept; a later or concurrent one stores nothing and <see cref="ISurveyResponseStore.SaveAsync"/>
/// reports it, so the capture answers as the email path does.
/// </summary>
/// <remarks>Linked into Verbara.Platform.Storage.Postgres.Tests.</remarks>
public abstract class SurveyResponseOneRatingContract
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    protected static readonly TenantId Tenant = new("t-703");

    /// <summary>A new, empty store.</summary>
    protected abstract Task<ISurveyResponseStore> NewStoreAsync();

    protected static SurveyResponse Capture(
        string channel, int rating, string conversationId = "conv-703", string surveyId = "srv-1", TenantId? tenant = null,
        int secondsLater = 0) => new()
    {
        ResponseId = EntityId.New(),
        SurveyId = EntityId.From(surveyId),
        TenantId = tenant ?? Tenant,
        ConversationId = EntityId.From(conversationId),
        ContactId = EntityId.From(conversationId),
        Answers = [new SurveyAnswer(EntityId.From(SurveyQuestionIds.CsatRating), rating.ToString(System.Globalization.CultureInfo.InvariantCulture))],
        SubmittedAt = T0.AddSeconds(secondsLater),
        Channel = channel,
        QueueName = "support",
        Rating = rating,
        CapturedAt = T0.AddSeconds(secondsLater),
    };

    protected static async Task<IReadOnlyList<SurveyResponse>> RowsAsync(
        ISurveyResponseStore store, string conversationId = "conv-703", TenantId? tenant = null) =>
        await store.GetByConversationAsync(tenant ?? Tenant, EntityId.From(conversationId), CancellationToken.None);

    [Theory]
    [InlineData("email")]
    [InlineData("sms")]
    [InlineData("webchat")]
    [InlineData("voice")]
    public async Task SaveAsync_ShouldKeepTheFirstRatingAndReportTheSecondNotStored_WhenTheSameKeyIsCapturedTwice(string channel)
    {
        var store = await NewStoreAsync();

        var first = await store.SaveAsync(Capture(channel, 5), CancellationToken.None);
        var second = await store.SaveAsync(Capture(channel, 1, secondsLater: 60), CancellationToken.None);

        first.Should().BeTrue();
        second.Should().BeFalse("one {0} rating per conversation and survey", channel);
        (await RowsAsync(store)).Should().ContainSingle().Which.Rating.Should().Be(5, "the first rating is kept");
    }

    [Theory]
    [InlineData("email")]
    [InlineData("sms")]
    [InlineData("webchat")]
    [InlineData("voice")]
    public async Task SaveAsync_ShouldStoreOneRatingAndReportOneStored_WhenCapturesOfOneKeyRunConcurrently(string channel)
    {
        var store = await NewStoreAsync();
        var captures = Enumerable.Range(1, 16).Select(i => Capture(channel, 1 + (i % 5), secondsLater: i)).ToList();

        using var start = new ManualResetEventSlim(false);
        var tasks = captures
            .Select(c => Task.Run(async () =>
            {
                start.Wait();
                return await store.SaveAsync(c, CancellationToken.None);
            }))
            .ToList();
        start.Set();
        var stored = await Task.WhenAll(tasks);

        stored.Count(s => s).Should().Be(1, "exactly one concurrent {0} capture is stored", channel);
        var row = (await RowsAsync(store)).Should().ContainSingle().Subject;
        captures[Array.IndexOf(stored, true)].ResponseId.Should().Be(row.ResponseId, "the stored row is the capture reported as stored");
    }

    [Theory]
    [InlineData("webchat")]
    [InlineData("voice")]
    public async Task SaveAsync_ShouldStoreEachRating_WhenTheKeysDiffer(string channel)
    {
        var store = await NewStoreAsync();
        var other = new TenantId("t-703-b");
        var otherChannel = channel == "webchat" ? "voice" : "webchat";

        // Another survey, another channel, another tenant on the same conversation, and another conversation.
        (await store.SaveAsync(Capture(channel, 5), CancellationToken.None)).Should().BeTrue();
        (await store.SaveAsync(Capture(channel, 4, surveyId: "srv-2"), CancellationToken.None)).Should().BeTrue();
        (await store.SaveAsync(Capture(otherChannel, 3), CancellationToken.None)).Should().BeTrue();
        (await store.SaveAsync(Capture(channel, 2, tenant: other), CancellationToken.None)).Should().BeTrue();
        (await store.SaveAsync(Capture(channel, 1, conversationId: "conv-703-b"), CancellationToken.None)).Should().BeTrue();

        (await RowsAsync(store)).Should().HaveCount(3);
        (await RowsAsync(store, tenant: other)).Should().ContainSingle();
        (await RowsAsync(store, conversationId: "conv-703-b")).Should().ContainSingle();
    }
}
