using System.Threading;
using System.Threading.Tasks;
using Verbara.Platform.Conversations;
using Verbara.Platform.Core;
using Verbara.Platform.Queues;
using Verbara.Platform.Queues.Services;
using NSubstitute;
using Xunit;
using FluentAssertions;

namespace Verbara.Platform.Queues.Tests.Services;

public class PersistentAgentCapacityServiceTests
{
    private static readonly TenantId Tenant = new("t1");
    private static readonly EntityId AgentId = EntityId.From("a-001");

    private static (PersistentAgentCapacityService Sut, IAgentCapacityStore Store, IConversationStore ConvStore, IAgentCapacityResolver Resolver) CreateSut(
        ChannelCapacity? effective = null,
        IReadOnlyList<Conversation>? activeConversations = null)
    {
        var resolver = Substitute.For<IAgentCapacityResolver>();
        resolver.ResolveAsync(Tenant, Arg.Any<EntityId>(), Arg.Any<CancellationToken>())
            .Returns(effective ?? new ChannelCapacity());

        var capacityStore = Substitute.For<IAgentCapacityStore>();
        capacityStore.ListByTenantAsync(Tenant, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<AgentCapacityRecord>>([]));

        var conversationStore = Substitute.For<IConversationStore>();
        conversationStore.ListByStateAsync(Tenant, ConversationState.Active, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<Conversation>>(activeConversations ?? []));
        conversationStore.ListByStateAsync(Tenant, ConversationState.OnHold, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<Conversation>>([]));
        conversationStore.ListByStateAsync(Tenant, ConversationState.Consulting, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<Conversation>>([]));

        var sut = new PersistentAgentCapacityService(resolver, capacityStore, conversationStore);
        return (sut, capacityStore, conversationStore, resolver);
    }

    private static Conversation MakeActiveConversation(ChannelType channel, string suffix) => new()
    {
        ConversationId = EntityId.From($"c-{channel}-{suffix}"),
        TenantId = Tenant,
        ContactId = EntityId.From($"contact-{suffix}"),
        Channel = channel,
        Owner = ConversationOwner.ForAgent(AgentId),
        State = ConversationState.Active,
        CreatedAt = DateTimeOffset.UtcNow,
    };

    [Fact]
    public async Task ReserveAsync_ShouldPersistToStore()
    {
        var (sut, store, _, _) = CreateSut();

        await sut.ReserveAsync(Tenant, AgentId, ChannelType.Voice, CancellationToken.None);

        await store.Received(1).UpsertAsync(
            Arg.Is<AgentCapacityRecord>(r => r != null &&
                r.TenantId == Tenant.Value &&
                r.AgentId == AgentId.Value &&
                r.VoiceLoad == 1),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReleaseAsync_ShouldPersistToStore()
    {
        var (sut, store, _, _) = CreateSut();

        // Reserve first so there's something to release
        await sut.ReserveAsync(Tenant, AgentId, ChannelType.Voice, CancellationToken.None);
        store.ClearReceivedCalls();

        await sut.ReleaseAsync(Tenant, AgentId, ChannelType.Voice, CancellationToken.None);

        await store.Received(1).UpsertAsync(
            Arg.Is<AgentCapacityRecord>(r => r != null &&
                r.TenantId == Tenant.Value &&
                r.AgentId == AgentId.Value &&
                r.VoiceLoad == 0),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HasCapacityAsync_ShouldDelegateCorrectly()
    {
        var (sut, _, _, _) = CreateSut(new ChannelCapacity { MaxVoice = 1 });

        var hasBefore = await sut.HasCapacityAsync(Tenant, AgentId, ChannelType.Voice, CancellationToken.None);
        hasBefore.Should().BeTrue();

        await sut.ReserveAsync(Tenant, AgentId, ChannelType.Voice, CancellationToken.None);

        var hasAfter = await sut.HasCapacityAsync(Tenant, AgentId, ChannelType.Voice, CancellationToken.None);
        hasAfter.Should().BeFalse();
    }

    // ─── W6-A4 — pooled chat persistence + reconcile pooling ─────────────────────

    [Fact]
    public async Task PersistCurrentLoadsAsync_ShouldPersistPooledChatLoad_WhenNonWebChatActive()
    {
        var (sut, store, _, _) = CreateSut(new ChannelCapacity { MaxChat = 5, MaxTotal = 10 });

        await sut.ReserveAsync(Tenant, AgentId, ChannelType.WhatsApp, CancellationToken.None);
        store.ClearReceivedCalls();

        await sut.ReserveAsync(Tenant, AgentId, ChannelType.WhatsApp, CancellationToken.None);

        // The persisted record's ChatLoad reflects the POOLED chat total (2), not 0 — even though
        // the work is WhatsApp-typed, the inner pools it onto the canonical WebChat bucket.
        await store.Received(1).UpsertAsync(
            Arg.Is<AgentCapacityRecord>(r => r != null &&
                r.TenantId == Tenant.Value &&
                r.AgentId == AgentId.Value &&
                r.ChatLoad == 2),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReconcileAsync_ShouldPoolChatFamily_WhenMixedActiveConversations()
    {
        var active = new List<Conversation>
        {
            MakeActiveConversation(ChannelType.WhatsApp, "1"),
            MakeActiveConversation(ChannelType.Messenger, "2"),
            MakeActiveConversation(ChannelType.WebChat, "3"),
        };

        var (sut, _, _, _) = CreateSut(
            new ChannelCapacity { MaxChat = 3, MaxTotal = 5 },
            activeConversations: active);

        // First call triggers reconcile: 3 mixed chat-family conversations pool into the single
        // WebChat bucket → MaxChat=3 is now full, so the next chat is rejected.
        var hasCapacity = await sut.HasCapacityAsync(Tenant, AgentId, ChannelType.WhatsApp, CancellationToken.None);

        hasCapacity.Should().BeFalse();

        // The pooled count is exactly 3 (not split per raw channel).
        var pooled = await sut.GetCurrentLoadAsync(Tenant, AgentId, ChannelType.WebChat, CancellationToken.None);
        pooled.Should().Be(3);
    }

    // ─── TryReserveAsync (agent-started-conversations, design D14) ───────────

    [Fact]
    public async Task TryReserveAsync_ShouldPersistLoad_WhenCapacityIsFree()
    {
        var (sut, store, _, _) = CreateSut();

        var reserved = await sut.TryReserveAsync(Tenant, AgentId, ChannelType.WhatsApp, CancellationToken.None);

        reserved.Should().BeTrue();
        await store.Received().UpsertAsync(
            Arg.Is<AgentCapacityRecord>(r => r.AgentId == AgentId.Value && r.ChatLoad == 1), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TryReserveAsync_ShouldReturnFalseWithoutWriting_WhenAtMax()
    {
        var (sut, store, _, _) = CreateSut(new ChannelCapacity { MaxChat = 1 });
        await sut.ReserveAsync(Tenant, AgentId, ChannelType.WebChat, CancellationToken.None);
        store.ClearReceivedCalls();

        var reserved = await sut.TryReserveAsync(Tenant, AgentId, ChannelType.WhatsApp, CancellationToken.None);

        reserved.Should().BeFalse();
        await store.DidNotReceiveWithAnyArgs().UpsertAsync(default!, default);
    }

    [Fact]
    public async Task TryReserveAsync_ShouldLeaveNothingReserved_WhenPersistingTheLoadFails()
    {
        var (sut, store, _, _) = CreateSut();
        await sut.GetCurrentLoadAsync(Tenant, AgentId, ChannelType.WebChat, CancellationToken.None); // reconcile first
        store.UpsertAsync(Arg.Any<AgentCapacityRecord>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new InvalidOperationException("capacity table unavailable"));

        var act = () => sut.TryReserveAsync(Tenant, AgentId, ChannelType.WhatsApp, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
        (await sut.GetCurrentLoadAsync(Tenant, AgentId, ChannelType.WhatsApp, CancellationToken.None)).Should().Be(0);
    }

    [Fact]
    public async Task ReserveAsync_ShouldCountConversationOnce_WhenReservedBeforeTheConversationIsSavedActive()
    {
        // The contract the voice paths rely on (#360): the first use rebuilds the load from the saved Active
        // Conversations, so a caller reserves BEFORE it saves its own Conversation Active. Then the rebuild finds
        // nothing, the reservation is the call's one unit, and the hangup's release brings the load back to 0.
        var active = new List<Conversation>();
        var (sut, store, convStore, _) = CreateSut();
        convStore.ListByStateAsync(Tenant, ConversationState.Active, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<IReadOnlyList<Conversation>>([.. active]));

        await sut.ReserveAsync(Tenant, AgentId, ChannelType.Voice, CancellationToken.None);
        active.Add(MakeActiveConversation(ChannelType.Voice, "first-call"));
        var duringCall = await sut.GetCurrentLoadAsync(Tenant, AgentId, ChannelType.Voice, CancellationToken.None);
        await sut.ReleaseAsync(Tenant, AgentId, ChannelType.Voice, CancellationToken.None);

        duringCall.Should().Be(1);
        (await sut.GetCurrentLoadAsync(Tenant, AgentId, ChannelType.Voice, CancellationToken.None)).Should().Be(0);
        await store.Received(1).UpsertAsync(
            Arg.Is<AgentCapacityRecord>(r => r != null && r.AgentId == AgentId.Value && r.VoiceLoad == 1),
            Arg.Any<CancellationToken>());
        await store.Received(1).UpsertAsync(
            Arg.Is<AgentCapacityRecord>(r => r != null && r.AgentId == AgentId.Value && r.VoiceLoad == 0),
            Arg.Any<CancellationToken>());
    }

    // ─── Per-tenant reconcile (#478) ──────────────────────────────────────────
    //
    // A fresh service stands for a fresh API process: the reconcile must rebuild EACH tenant's load on that
    // tenant's own first use, count every agent-held state (Active, OnHold, Consulting), run once per tenant
    // when first uses race, and run again after a reconcile that failed.

    private static readonly TenantId OtherTenant = new("t2");

    private static Conversation MakeHeldConversation(TenantId tenant, ChannelType channel, ConversationState state, string suffix) => new()
    {
        ConversationId = EntityId.From($"c-{tenant.Value}-{channel}-{state}-{suffix}"),
        TenantId = tenant,
        ContactId = EntityId.From($"contact-{tenant.Value}-{suffix}"),
        Channel = channel,
        Owner = ConversationOwner.ForAgent(AgentId),
        State = state,
        CreatedAt = DateTimeOffset.UtcNow,
    };

    private static (PersistentAgentCapacityService Sut, IConversationStore ConvStore) CreateRestartedSut(
        Func<TenantId, ConversationState, Task<IReadOnlyList<Conversation>>> rows)
    {
        var resolver = Substitute.For<IAgentCapacityResolver>();
        resolver.ResolveAsync(Arg.Any<TenantId>(), Arg.Any<EntityId>(), Arg.Any<CancellationToken>())
            .Returns(new ChannelCapacity());
        var conversationStore = Substitute.For<IConversationStore>();
        conversationStore.ListByStateAsync(Arg.Any<TenantId>(), Arg.Any<ConversationState>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ci => rows(ci.ArgAt<TenantId>(0), ci.ArgAt<ConversationState>(1)));
        var sut = new PersistentAgentCapacityService(resolver, Substitute.For<IAgentCapacityStore>(), conversationStore);
        return (sut, conversationStore);
    }

    private static Task<IReadOnlyList<Conversation>> Rows(params Conversation[] rows) =>
        Task.FromResult<IReadOnlyList<Conversation>>(rows);

    [Fact]
    public async Task GetCurrentLoadAsync_ShouldRebuildEachTenantsLoad_WhenTwoTenantsFirstUseAfterRestart()
    {
        var (sut, _) = CreateRestartedSut((tenant, state) => state == ConversationState.Active
            ? Rows(MakeHeldConversation(tenant, ChannelType.Voice, state, "1"))
            : Rows());

        var first = await sut.GetCurrentLoadAsync(Tenant, AgentId, ChannelType.Voice, CancellationToken.None);
        var second = await sut.GetCurrentLoadAsync(OtherTenant, AgentId, ChannelType.Voice, CancellationToken.None);

        first.Should().Be(1);
        second.Should().Be(1, "the second tenant's first use after a restart must rebuild its own load");
    }

    [Theory]
    [InlineData(ConversationState.OnHold)]
    [InlineData(ConversationState.Consulting)]
    public async Task GetCurrentLoadAsync_ShouldCountTheChat_WhenItIsHeldInANonActiveAgentState(ConversationState heldState)
    {
        var (sut, _) = CreateRestartedSut((tenant, state) => state == heldState
            ? Rows(MakeHeldConversation(tenant, ChannelType.WhatsApp, state, "1"))
            : Rows());

        var load = await sut.GetCurrentLoadAsync(Tenant, AgentId, ChannelType.WebChat, CancellationToken.None);

        load.Should().Be(1, $"a chat in {heldState} still holds one unit of the agent's capacity");
    }

    [Fact]
    public async Task GetCurrentLoadAsync_ShouldReconcileOnceAndMakeEveryCallerWait_WhenFirstUsesForOneTenantRace()
    {
        // The widened window: the Active read blocks until the test opens the gate, so the second first use
        // arrives while the first one's reconcile is still in flight.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (sut, convStore) = CreateRestartedSut(async (tenant, state) =>
        {
            if (state != ConversationState.Active)
                return [];
            await gate.Task.ConfigureAwait(false);
            return [MakeHeldConversation(tenant, ChannelType.Voice, state, "1")];
        });

        var first = sut.GetCurrentLoadAsync(Tenant, AgentId, ChannelType.Voice, CancellationToken.None);
        var second = sut.GetCurrentLoadAsync(Tenant, AgentId, ChannelType.Voice, CancellationToken.None);
        var secondFinishedBeforeTheReconcile = second.IsCompleted;
        gate.SetResult();
        var loads = await Task.WhenAll(first, second);

        secondFinishedBeforeTheReconcile.Should().BeFalse("a racing first use must wait for the tenant's reconcile");
        loads.Should().Equal(1, 1);
        await convStore.Received(1).ListByStateAsync(Tenant, ConversationState.Active, Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetCurrentLoadAsync_ShouldReconcileAgain_WhenTheFirstReconcileFailed()
    {
        var reads = 0;
        var (sut, _) = CreateRestartedSut((tenant, state) =>
        {
            if (state != ConversationState.Active)
                return Rows();
            return Interlocked.Increment(ref reads) == 1
                ? Task.FromException<IReadOnlyList<Conversation>>(new InvalidOperationException("conversations table unavailable"))
                : Rows(MakeHeldConversation(tenant, ChannelType.Voice, state, "1"));
        });

        var firstUse = () => sut.GetCurrentLoadAsync(Tenant, AgentId, ChannelType.Voice, CancellationToken.None);
        await firstUse.Should().ThrowAsync<InvalidOperationException>();

        var load = await sut.GetCurrentLoadAsync(Tenant, AgentId, ChannelType.Voice, CancellationToken.None);

        load.Should().Be(1, "a failed reconcile must not leave the tenant marked as reconciled");
    }

    [Fact]
    public async Task GetCurrentLoadAsync_ShouldKeepTheReconcileInFlight_WhenAWaitingCallerIsCancelled()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (sut, convStore) = CreateRestartedSut(async (tenant, state) =>
        {
            if (state != ConversationState.Active)
                return [];
            await gate.Task.ConfigureAwait(false);
            return [MakeHeldConversation(tenant, ChannelType.Voice, state, "1")];
        });
        using var cts = new CancellationTokenSource();

        var cancelled = sut.GetCurrentLoadAsync(Tenant, AgentId, ChannelType.Voice, cts.Token);
        await cts.CancelAsync();
        // Bounded, so the unfixed service (which never observes the caller's token here) fails instead of hanging.
        var act = () => cancelled.WaitAsync(TimeSpan.FromSeconds(10));
        await act.Should().ThrowAsync<OperationCanceledException>();
        gate.SetResult();
        var load = await sut.GetCurrentLoadAsync(Tenant, AgentId, ChannelType.Voice, CancellationToken.None);

        load.Should().Be(1);
        await convStore.Received(1).ListByStateAsync(Tenant, ConversationState.Active, Arg.Any<int>(), Arg.Any<CancellationToken>());
    }
}
