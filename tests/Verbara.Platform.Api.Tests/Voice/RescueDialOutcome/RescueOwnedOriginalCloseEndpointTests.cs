using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Verbara.Platform.Api.Tests.Conversations;
using Verbara.Platform.Conversations;
using Verbara.Platform.Core;
using Verbara.Platform.Identity;
using Verbara.Platform.Queues;

namespace Verbara.Platform.Api.Tests.Voice.RescueDialOutcome;

/// <summary>
/// rescue-callback-follows-the-dial-outcome task 1.7 (design D10, spec "A human close ends the rescue"), over the real
/// <c>Program.cs</c> pipeline: <c>POST /conversations/{id}/close</c> closes a pending and a stuck voice original, and a
/// later rescue transition on it loses. Spec audit round 3, F3: <c>POST /typify</c> on a voice original writes a
/// submission and leaves it in <c>WrapUp</c> under the rescue, so typification alone ends nothing; the close does.
/// </summary>
public sealed class RescueOwnedOriginalCloseEndpointTests : IClassFixture<ConversationOwnershipApiFactory>
{
    private readonly ConversationOwnershipApiFactory _factory;

    public RescueOwnedOriginalCloseEndpointTests(ConversationOwnershipApiFactory factory) => _factory = factory;

    /// <summary>The rescue ownership of the seeded original.</summary>
    public enum Ownership
    {
        /// <summary>Pending and taken by the worker, one call counted.</summary>
        Pending,

        /// <summary>Escalated to the supervisor.</summary>
        Stuck,
    }

    private static Dictionary<string, string> MetadataOf(Ownership ownership) => ownership switch
    {
        Ownership.Pending => new()
        {
            [CallbackRescueKeys.PendingCallbackEval] = "true",
            ["agentLegAbnormal"] = "true",
            ["callbackNumber"] = "+15550100",
            [CallbackRescueKeys.CallbackRescueTaken] = "true",
            [CallbackRescueKeys.CallbackAttempts] = "1",
        },
        Ownership.Stuck => new()
        {
            ["agentLegAbnormal"] = "true",
            ["callbackNumber"] = "+15550100",
            [CallbackRescueKeys.CallbackRescueTaken] = "true",
            [CallbackRescueKeys.CallbackStuck] = "true",
        },
        _ => throw new ArgumentOutOfRangeException(nameof(ownership), ownership, null),
    };

    private static RescueStepExpectation LaterStepOf(Ownership ownership) => ownership == Ownership.Stuck
        ? new RescueStepExpectation { Ownership = RescueOwnership.Stuck, DialActionId = string.Empty, DialStates = [string.Empty] }
        : RescueStepExpectation.PendingWithNoAttemptInFlight(attempts: 1);

    private Conversation SeedOriginal(Agent agent, Ownership ownership) =>
        _factory.SeedConversation(
            ConversationOwner.ForAgent(agent.AgentId), ConversationState.WrapUp, MetadataOf(ownership), ChannelType.Voice);

    private IConversationStore Store() => _factory.Services.GetRequiredService<IConversationStore>();

    [Theory]
    [InlineData(Ownership.Pending)]
    [InlineData(Ownership.Stuck)]
    public async Task Close_ShouldCloseTheOriginalAndMakeALaterRescueStepLose_WhenTheAgentClosesARescueOwnedOriginal(Ownership ownership)
    {
        var (user, agent) = _factory.NewAgent("former");
        var original = SeedOriginal(agent, ownership);
        using var client = _factory.ClientFor(user);

        var response = await client.PostAsync(ConversationOwnershipEndpointTests.Route(original, "close"), content: null);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var closed = _factory.Load(original.ConversationId)!;
        closed.State.Should().Be(ConversationState.Closed, "a human close ends the rescue, pending or stuck (design D10)");
        var metadataAtClose = closed.Metadata.ToDictionary(kv => kv.Key, kv => kv.Value);
        var auditAtClose = _factory.AuditOf(original.ConversationId).Count;

        var step = await Store().TryApplyRescueStepAsync(
            ConversationOwnershipApiFactory.Tenant, original.ConversationId, LaterStepOf(ownership),
            PersistNextAttempt(), CancellationToken.None);

        step.Should().BeFalse("the original left WrapUp, so the rescue's next transition loses and places no call (design D11)");
        var after = _factory.Load(original.ConversationId)!;
        after.State.Should().Be(ConversationState.Closed);
        after.Metadata.Should().BeEquivalentTo(metadataAtClose, "a lost step writes nothing on the original");
        _factory.AuditOf(original.ConversationId).Should().HaveCount(auditAtClose, "a lost step audits nothing on the original");
    }

    [Theory]
    [InlineData(Ownership.Pending)]
    [InlineData(Ownership.Stuck)]
    public async Task Close_ShouldCloseTheOriginalAndAuditBySupervisor_WhenASupervisorClosesARescueOwnedOriginal(Ownership ownership)
    {
        var supervisor = _factory.NewUser(UserRole.Supervisor, "supervisor");
        var (_, agent) = _factory.NewAgent("former");
        var original = SeedOriginal(agent, ownership);
        using var client = _factory.ClientFor(supervisor);

        var response = await client.PostAsync(ConversationOwnershipEndpointTests.Route(original, "close"), content: null);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        _factory.Load(original.ConversationId)!.State.Should().Be(ConversationState.Closed);
        _factory.AuditOf(original.ConversationId).Should().ContainSingle(e => e.Action == "conversation.closed");
        (await Store().TryApplyRescueStepAsync(
                ConversationOwnershipApiFactory.Tenant, original.ConversationId, LaterStepOf(ownership),
                PersistNextAttempt(), CancellationToken.None))
            .Should().BeFalse();
    }

    [Theory]
    [InlineData(Ownership.Pending)]
    [InlineData(Ownership.Stuck)]
    public async Task Typify_ShouldLeaveTheOriginalInWrapUpUnderTheRescueUntilTheClose_WhenTheAgentTypifiesARescueOwnedVoiceOriginal(Ownership ownership)
    {
        // Spec audit round 3, F3: the voice branch of /typify writes a submission and never moves the conversation, so
        // typification does not end the rescue (design D10 as corrected in ADR-0054 §6). The wrap-up timeout's list and
        // close still exclude the typified original, the rescue keeps it, and the close is what ends it.
        _factory.EnsureTypificationSchema();
        var (user, agent) = _factory.NewAgent("former");
        var original = SeedOriginal(agent, ownership);
        using var client = _factory.ClientFor(user);

        var typify = await client.PostAsJsonAsync(
            ConversationOwnershipEndpointTests.Route(original, "typify"), ConversationOwnershipEndpointTests.TypifyBody());

        typify.StatusCode.Should().Be(HttpStatusCode.OK, await typify.Content.ReadAsStringAsync());
        var typified = _factory.Load(original.ConversationId)!;
        typified.State.Should().Be(ConversationState.WrapUp, "voice typification leaves the conversation where the bridge put it");
        typified.Metadata.Should().Contain(MetadataOf(ownership), "typification writes no rescue key");
        var store = Store();
        var farFuture = DateTimeOffset.UtcNow.AddDays(1);
        (await store.ListExpiredWrapUpAsync(ConversationOwnershipApiFactory.Tenant, farFuture, 1000, CancellationToken.None))
            .Select(c => c.ConversationId).Should().NotContain(original.ConversationId);
        (await store.TryTimeoutCloseWrapUpAsync(ConversationOwnershipApiFactory.Tenant, original.ConversationId, farFuture, CancellationToken.None))
            .Should().BeFalse("the wrap-up timeout does not close a typified original the rescue still owns");
        (await store.CountActiveWorkAsync(ConversationOwnershipApiFactory.Tenant, agent.AgentId, CancellationToken.None))
            .Should().Be(0, "an original taken by the rescue is not the former agent's work, typified or not");

        var close = await client.PostAsync(ConversationOwnershipEndpointTests.Route(original, "close"), content: null);

        close.StatusCode.Should().Be(HttpStatusCode.OK, await close.Content.ReadAsStringAsync());
        _factory.Load(original.ConversationId)!.State.Should().Be(ConversationState.Closed);
    }

    [Fact]
    public async Task Close_ShouldWinAgainstAPendingFailedDialThatStillRemovesItsRow_WhenTheAgentClosesTheOriginalBeforeTheOutcome()
    {
        // rescue-callback-follows-the-dial-outcome task 2.4 (design D10, D11): a human close of the original and the failed
        // outcome of its call in flight. The close wins; the outcome's transition loses, so nothing is audited, scheduled or
        // escalated on the original, and the failed dial's rescue row is still removed (an observed failure removes it won
        // or lost).
        var (user, agent) = _factory.NewAgent("former");
        var rescueId = EntityId.New();
        var startedAt = DateTimeOffset.UtcNow;
        var metadata = MetadataOf(Ownership.Pending);
        metadata[CallbackRescueKeys.DialRescueId] = rescueId.Value;
        metadata[CallbackRescueKeys.DialActionId] = Verbara.Platform.Api.Services.RescueDialEntry.IdFor(rescueId);
        metadata[CallbackRescueKeys.DialAttempt] = "1";
        metadata[CallbackRescueKeys.DialStartedAt] = startedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        metadata[CallbackRescueKeys.DialDeadline] = startedAt.AddMinutes(1).ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        metadata[CallbackRescueKeys.DialState] = CallbackRescueDialState.Accepted;
        var original = _factory.SeedConversation(ConversationOwner.ForAgent(agent.AgentId), ConversationState.WrapUp, metadata, ChannelType.Voice);
        var row = new Conversation
        {
            ConversationId = rescueId,
            TenantId = ConversationOwnershipApiFactory.Tenant,
            ContactId = original.ContactId,
            Channel = ChannelType.Voice,
            State = ConversationState.Queued,
            CreatedAt = startedAt,
            UpdatedAt = startedAt,
            QueuePriority = -1,
        };
        row.SetMetadata(CallbackRescueRow.DirectionKey, CallbackRescueRow.Direction);
        row.SetMetadata("rescuedFrom", original.ConversationId.Value);
        await Store().SaveAsync(row, CancellationToken.None);
        var entry = Verbara.Platform.Api.Services.RescueDialEntry.FromRecord(
            ConversationOwnershipApiFactory.Tenant, original.ConversationId, metadata)!;
        using var observer = new OutcomeApplierRig(Store());
        using var client = _factory.ClientFor(user);

        var response = await client.PostAsync(ConversationOwnershipEndpointTests.Route(original, "close"), content: null);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var auditAtClose = _factory.AuditOf(original.ConversationId).Count;
        var step = await observer.Applier.ApplyOutcomeAsync(
            observer.Outcome(entry, Verbara.Platform.Api.Services.RescueDialOutcomeClass.Busy, cause: 17), CancellationToken.None);

        step.Should().Be(Verbara.Platform.Api.Services.RescueOutcomeStep.Lost, "the close won the original");
        var closed = _factory.Load(original.ConversationId)!;
        closed.State.Should().Be(ConversationState.Closed);
        closed.Metadata.Should().NotContainKey(CallbackRescueKeys.NextAttemptAt).And.NotContainKey(CallbackRescueKeys.CallbackStuck);
        observer.AuditActions().Should().BeEmpty("no rescue audit on the original after the close");
        _factory.AuditOf(original.ConversationId).Should().HaveCount(auditAtClose);
        _factory.Load(rescueId).Should().BeNull("the failed dial's rescue row is still removed");
    }

    // The persist step a worker would apply next: attempt 2 with a new action id.
    private static RescueStepChange PersistNextAttempt() => new()
    {
        Set = new Dictionary<string, string>
        {
            [CallbackRescueKeys.CallbackAttempts] = "2",
            [CallbackRescueKeys.DialActionId] = "rescue-late",
            [CallbackRescueKeys.DialState] = "sending",
        },
    };
}
