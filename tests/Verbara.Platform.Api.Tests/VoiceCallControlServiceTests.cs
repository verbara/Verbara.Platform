using Verbara.Platform.Api.Services;
using Verbara.Platform.Api.Tests.Logging;
using Verbara.Platform.Api.Tests.OutboundTrunk;
using Verbara.Platform.Conversations;
using Verbara.Platform.Core;
using Verbara.Platform.Queues;
using Verbara.Sdk;
using Verbara.Sdk.Ami.Actions;
using Verbara.Sdk.Ami.Connection;
using Verbara.Sdk.Live.Server;
using Verbara.Sdk.Pro.Cluster.Leadership;
using Verbara.Sdk.Pro.MultiTenant;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;
using static Verbara.Platform.Api.Tests.OutboundTrunk.TrunkFakes;

namespace Verbara.Platform.Api.Tests;

/// <summary>
/// 3B.2c blind transfer. Verifies the leader gate, the customer-channel correlation, and the exact
/// AMI Setvar + Redirect emitted per target kind (queue → [stasis-queue]; agent → [transfer-agent]).
/// </summary>
public sealed class VoiceCallControlServiceTests : IDisposable
{
    private const string Tenant = "acme";
    private const string CustomerChannel = "PJSIP/acme-trunk-2-00000001";
    private static readonly TenantId TenantId = new(Tenant);

    private const string DefaultTrunk = "pstn-default";
    private const string DefaultHost = "198.51.100.7";

    private readonly IConversationStore _conversations = Substitute.For<IConversationStore>();
    private readonly IQueueStore _queues = Substitute.For<IQueueStore>();
    private readonly IAgentStore _agents = Substitute.For<IAgentStore>();
    private readonly ITenantStore _tenants = Substitute.For<ITenantStore>();
    private readonly IAmiConnection _ami = Substitute.For<IAmiConnection>();
    private readonly FakeTrunkStore _trunks = new FakeTrunkStore()
        .Add(Tenant, IpTrunk(7, DefaultTrunk, DefaultHost))
        .Add(Tenant, IpTrunk(1, "premium-sip"))
        .Add(Tenant, IpTrunk(5, "range", "203.0.113.0/24"));
    private readonly VerbaraServerPool _serverPool =
        new(Substitute.For<IAmiConnectionFactory>(), NullLoggerFactory.Instance);

    public void Dispose() => _serverPool.DisposeAsync().AsTask().GetAwaiter().GetResult();

    private VoiceCallControlService CreateService(
        bool isLeader = true,
        bool withServer = true,
        FakeRouteStore? routes = null,
        string? defaultTrunk = DefaultTrunk,
        ILogger<VoiceCallControlService>? logger = null)
    {
        if (withServer)
            _serverPool.AddExistingServer("primary", new VerbaraServer(_ami, NullLogger<VerbaraServer>.Instance));
        _tenants.GetAsync(Tenant, Arg.Any<CancellationToken>())
            .Returns(new Tenant { TenantId = Tenant, Name = "Acme", Options = new TenantOptions { OutboundCallerId = "+15558675309" } });
        var leader = Substitute.For<IClusterLeader>();
        leader.IsLeader.Returns(isLeader);
        leader.Resource.Returns(VoiceLeaderResources.AmiOwner);
        return new VoiceCallControlService(
            _conversations, _queues, _agents, _serverPool, Resolver(routes, _trunks, defaultTrunk), _tenants, leader,
            logger ?? NullLogger<VoiceCallControlService>.Instance);
    }

    private static Conversation VoiceConversation(bool withChannel = true, EntityId? owner = null)
    {
        var conv = new Conversation
        {
            ConversationId = EntityId.New(),
            TenantId = TenantId,
            ContactId = EntityId.New(),
            Channel = ChannelType.Voice,
            State = ConversationState.Active,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        if (owner is not null)
            conv.Owner = new ConversationOwner(ConversationOwnerKind.Agent, owner);
        if (withChannel)
            conv.SetMetadata("customerChannel", CustomerChannel);
        return conv;
    }

    [Fact]
    public async Task BlindTransferAsync_ShouldReturnNotLeader_WhenNotLeader()
    {
        var sut = CreateService(isLeader: false);
        var outcome = await sut.BlindTransferAsync(
            TenantId, EntityId.New(), new VoiceTransferTarget(VoiceTransferKind.Queue, "q1"), CancellationToken.None);
        outcome.Accepted.Should().BeFalse();
        outcome.Error.Should().Be("not-leader");
    }

    [Fact]
    public async Task BlindTransferAsync_ShouldReturnChannelUnknown_WhenCustomerChannelMissing()
    {
        var conv = VoiceConversation(withChannel: false);
        _conversations.GetByIdAsync(TenantId, conv.ConversationId, Arg.Any<CancellationToken>()).Returns(conv);
        var sut = CreateService();

        var outcome = await sut.BlindTransferAsync(
            TenantId, conv.ConversationId, new VoiceTransferTarget(VoiceTransferKind.Queue, "q1"), CancellationToken.None);

        outcome.Error.Should().Be("channel-unknown");
    }

    [Fact]
    public async Task BlindTransferAsync_ShouldSetQueueNameAndRedirectToStasisQueue_WhenQueueTarget()
    {
        var conv = VoiceConversation();
        _conversations.GetByIdAsync(TenantId, conv.ConversationId, Arg.Any<CancellationToken>()).Returns(conv);
        var queueId = EntityId.New();
        _queues.GetByIdAsync(TenantId, queueId, Arg.Any<CancellationToken>()).Returns(new Queue
        {
            QueueId = queueId, TenantId = TenantId, Name = "Sales", CreatedAt = DateTimeOffset.UtcNow,
        });
        var sut = CreateService();

        var outcome = await sut.BlindTransferAsync(
            TenantId, conv.ConversationId, new VoiceTransferTarget(VoiceTransferKind.Queue, queueId.Value), CancellationToken.None);

        outcome.Accepted.Should().BeTrue();
        await _ami.Received().SendActionAsync(
            Arg.Is<SetVarAction>(v => v != null && v.Channel == CustomerChannel
                && v.Variable == "QUEUE_NAME" && v.Value == "acme-Sales"),
            Arg.Any<CancellationToken>());
        await _ami.Received().SendActionAsync(
            Arg.Is<RedirectAction>(r => r != null && r.Channel == CustomerChannel
                && r.Context == "stasis-queue" && r.Exten == "s"),
            Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// csat-reaches-the-customer task 2.2 (design D-overlap; spec "Transferred calls are not surveyed"): a transfer of
    /// kind <c>queue</c> re-enters <c>[stasis-queue]</c>, so it clears <c>CSAT_OFFER</c> and <c>CSAT_QOPTS</c> before
    /// its Redirect, whatever the target queue's CSAT setting (cell 0.4, <c>PLT-CSAT-07</c>: without the clear an
    /// unmarked target queue is surveyed through the leftover mark).
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BlindTransferAsync_ShouldClearTheCsatMarkBeforeTheRedirect_WhenQueueTarget(bool targetCsatEnabled)
    {
        var conv = VoiceConversation();
        _conversations.GetByIdAsync(TenantId, conv.ConversationId, Arg.Any<CancellationToken>()).Returns(conv);
        var queueId = EntityId.New();
        _queues.GetByIdAsync(TenantId, queueId, Arg.Any<CancellationToken>()).Returns(new Queue
        {
            QueueId = queueId, TenantId = TenantId, Name = "Sales", CreatedAt = DateTimeOffset.UtcNow,
            Csat = new CsatConfig(targetCsatEnabled, null, 100),
        });
        var sut = CreateService();

        var outcome = await sut.BlindTransferAsync(
            TenantId, conv.ConversationId, new VoiceTransferTarget(VoiceTransferKind.Queue, queueId.Value), CancellationToken.None);

        outcome.Accepted.Should().BeTrue();
        var sent = _ami.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IAmiConnection.SendActionAsync))
            .Select(c => c.GetArguments()[0])
            .Select(a => a switch
            {
                SetVarAction v => $"SetVar:{v.Channel}:{v.Variable}={v.Value}",
                RedirectAction r => $"Redirect:{r.Channel}:{r.Context}",
                _ => a?.GetType().Name ?? "null",
            })
            .ToList();
        var redirect = sent.IndexOf($"Redirect:{CustomerChannel}:stasis-queue");
        redirect.Should().BeGreaterThanOrEqualTo(0);
        sent.IndexOf($"SetVar:{CustomerChannel}:CSAT_OFFER=").Should().BeInRange(0, redirect - 1,
            "the clear must reach the caller's channel before the Redirect re-enters [stasis-queue]");
        sent.IndexOf($"SetVar:{CustomerChannel}:CSAT_QOPTS=").Should().BeInRange(0, redirect - 1);
        sent.Should().NotContain(s => s.Contains(":CSAT_OFFER=1", StringComparison.Ordinal),
            "a transfer never marks the call, even into a CSAT-enabled queue");
    }

    /// <summary>
    /// csat-reaches-the-customer task 2.3 (spec "Transferred calls are not surveyed", design D-overlap): every blind
    /// transfer stamps the conversation <c>csatTransferred</c>, saved before its Redirect, so the survey step refuses
    /// the call whichever path brings its caller there.
    /// </summary>
    [Theory]
    [InlineData("queue")]
    [InlineData("agent")]
    public async Task BlindTransferAsync_ShouldStampCsatTransferredBeforeTheRedirect_WhenTheTransferIsAccepted(string kindName)
    {
        var conv = VoiceConversation();
        _conversations.GetByIdAsync(TenantId, conv.ConversationId, Arg.Any<CancellationToken>()).Returns(conv);
        var targetId = EntityId.New();
        _queues.GetByIdAsync(TenantId, targetId, Arg.Any<CancellationToken>()).Returns(new Queue
        {
            QueueId = targetId, TenantId = TenantId, Name = "Sales", CreatedAt = DateTimeOffset.UtcNow,
        });
        _agents.GetByIdAsync(TenantId, targetId, Arg.Any<CancellationToken>()).Returns(new Agent
        {
            AgentId = targetId, TenantId = TenantId, UserId = EntityId.New(),
            DisplayName = "B", State = AgentState.Available, CreatedAt = DateTimeOffset.UtcNow,
        });
        var order = new List<string>();
        _conversations.SaveAsync(Arg.Any<Conversation>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var redirected = _ami.ReceivedCalls().Any(c => c.GetArguments().FirstOrDefault() is RedirectAction);
                order.Add($"save:{ci.Arg<Conversation>().Metadata.GetValueOrDefault("csatTransferred")}:redirected={redirected}");
                return Task.CompletedTask;
            });
        var sut = CreateService();

        var outcome = await sut.BlindTransferAsync(
            TenantId, conv.ConversationId,
            new VoiceTransferTarget(kindName == "queue" ? VoiceTransferKind.Queue : VoiceTransferKind.Agent, targetId.Value),
            CancellationToken.None);

        outcome.Accepted.Should().BeTrue();
        order.Should().Equal("save:true:redirected=False");
        _ami.ReceivedCalls().Should().Contain(c => c.GetArguments().FirstOrDefault() is RedirectAction);
    }

    [Theory]
    [InlineData("agent")]
    [InlineData("external")]
    public async Task BlindTransferAsync_ShouldLeaveTheCsatVariablesAlone_WhenTheTargetIsNotAQueue(string kindName)
    {
        var kind = kindName == "agent" ? VoiceTransferKind.Agent : VoiceTransferKind.External;
        var conv = VoiceConversation();
        _conversations.GetByIdAsync(TenantId, conv.ConversationId, Arg.Any<CancellationToken>()).Returns(conv);
        var agentId = EntityId.New();
        _agents.GetByIdAsync(TenantId, agentId, Arg.Any<CancellationToken>())
            .Returns(new Agent
            {
                AgentId = agentId, TenantId = TenantId, UserId = EntityId.New(),
                DisplayName = "B", State = AgentState.Available, CreatedAt = DateTimeOffset.UtcNow,
            });
        var sut = CreateService();

        var outcome = await sut.BlindTransferAsync(
            TenantId, conv.ConversationId,
            new VoiceTransferTarget(kind, kind == VoiceTransferKind.Agent ? agentId.Value : "+15551230000"), CancellationToken.None);

        outcome.Accepted.Should().BeTrue();
        await _ami.DidNotReceive().SendActionAsync(
            Arg.Is<SetVarAction>(v => v != null && (v.Variable == "CSAT_OFFER" || v.Variable == "CSAT_QOPTS")),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task BlindTransferAsync_ShouldDialAgentAndRedirectToTransferAgent_WhenAgentTarget()
    {
        var conv = VoiceConversation();
        _conversations.GetByIdAsync(TenantId, conv.ConversationId, Arg.Any<CancellationToken>()).Returns(conv);
        var agentId = EntityId.New();
        _agents.GetByIdAsync(TenantId, agentId, Arg.Any<CancellationToken>()).Returns(new Agent
        {
            AgentId = agentId, TenantId = TenantId, UserId = EntityId.New(),
            DisplayName = "A", State = AgentState.Available, CreatedAt = DateTimeOffset.UtcNow,
        });
        var sut = CreateService();

        var outcome = await sut.BlindTransferAsync(
            TenantId, conv.ConversationId, new VoiceTransferTarget(VoiceTransferKind.Agent, agentId.Value), CancellationToken.None);

        outcome.Accepted.Should().BeTrue();
        await _ami.Received().SendActionAsync(
            Arg.Is<SetVarAction>(v => v != null && v.Variable == "TRANSFER_TARGET"
                && v.Value == $"PJSIP/acme-agent-{agentId.Value}"),
            Arg.Any<CancellationToken>());
        await _ami.Received().SendActionAsync(
            Arg.Is<RedirectAction>(r => r != null && r.Context == "transfer-agent" && r.Exten == "s"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task BlindTransferAsync_ShouldReturnQueueNotFound_WhenQueueMissing()
    {
        var conv = VoiceConversation();
        _conversations.GetByIdAsync(TenantId, conv.ConversationId, Arg.Any<CancellationToken>()).Returns(conv);
        _queues.GetByIdAsync(TenantId, Arg.Any<EntityId>(), Arg.Any<CancellationToken>()).Returns((Queue?)null);
        var sut = CreateService();

        var outcome = await sut.BlindTransferAsync(
            TenantId, conv.ConversationId, new VoiceTransferTarget(VoiceTransferKind.Queue, EntityId.New().Value), CancellationToken.None);

        outcome.Error.Should().Be("queue-not-found");
    }

    [Fact]
    public async Task BlindTransferAsync_ShouldRedirectToOutboundAgentWithTrunkAndCallerId_WhenExternalTarget()
    {
        var conv = VoiceConversation();
        _conversations.GetByIdAsync(TenantId, conv.ConversationId, Arg.Any<CancellationToken>()).Returns(conv);
        var sut = CreateService();

        var outcome = await sut.BlindTransferAsync(
            TenantId, conv.ConversationId, new VoiceTransferTarget(VoiceTransferKind.External, "+1 (555) 999-8888"), CancellationToken.None);

        outcome.Accepted.Should().BeTrue();
        await _ami.Received().SendActionAsync(
            Arg.Is<SetVarAction>(v => v != null && v.Channel == CustomerChannel && v.Variable == "TRUNK" && v.Value == "t-7"),
            Arg.Any<CancellationToken>());
        await _ami.Received().SendActionAsync(
            Arg.Is<SetVarAction>(v => v != null && v.Channel == CustomerChannel && v.Variable == "TRUNK_HOST" && v.Value == DefaultHost),
            Arg.Any<CancellationToken>());
        await _ami.Received().SendActionAsync(
            Arg.Is<SetVarAction>(v => v != null && v.Variable == "OUTBOUND_CALLERID" && v.Value == "+15558675309"),
            Arg.Any<CancellationToken>());
        await _ami.Received().SendActionAsync(
            Arg.Is<RedirectAction>(r => r != null && r.Channel == CustomerChannel
                && r.Context == "outbound-agent" && r.Exten == "+15559998888"), // normalized
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("+1 (555) 999-8888", "8888")]
    [InlineData("+911", "")]
    [InlineData("1234", "")]
    public async Task BlindTransferAsync_ShouldLogOnlyTheLastFourDigits_WhenExternalTarget(string number, string logged)
    {
        using var logs = new LogRecordCapture();
        using var loggers = new LoggerFactory([logs]);
        var conv = VoiceConversation();
        _conversations.GetByIdAsync(TenantId, conv.ConversationId, Arg.Any<CancellationToken>()).Returns(conv);
        var sut = CreateService(logger: loggers.CreateLogger<VoiceCallControlService>());

        var outcome = await sut.BlindTransferAsync(
            TenantId, conv.ConversationId, new VoiceTransferTarget(VoiceTransferKind.External, number), CancellationToken.None);

        outcome.Accepted.Should().BeTrue();
        var record = logs.Records.Should().ContainSingle().Subject;
        record.Message.Should().Be(
            $"[VOICE-XFER] Conversation {conv.ConversationId.Value} blind-transferred to External {logged}");
        record.StateValues.Should().Contain($"NumberLast4={logged}");
        record.StateValues.Should().NotContain(v => v.EndsWith($"={number}", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("queue", "Queue")]
    [InlineData("agent", "Agent")]
    public async Task BlindTransferAsync_ShouldLogTheTargetId_WhenQueueOrAgentTarget(string kindName, string loggedKind)
    {
        using var logs = new LogRecordCapture();
        using var loggers = new LoggerFactory([logs]);
        var kind = kindName == "agent" ? VoiceTransferKind.Agent : VoiceTransferKind.Queue;
        var conv = VoiceConversation();
        _conversations.GetByIdAsync(TenantId, conv.ConversationId, Arg.Any<CancellationToken>()).Returns(conv);
        var targetId = EntityId.New();
        _queues.GetByIdAsync(TenantId, targetId, Arg.Any<CancellationToken>()).Returns(new Queue
        {
            QueueId = targetId, TenantId = TenantId, Name = "Sales", CreatedAt = DateTimeOffset.UtcNow,
        });
        _agents.GetByIdAsync(TenantId, targetId, Arg.Any<CancellationToken>()).Returns(new Agent
        {
            AgentId = targetId, TenantId = TenantId, UserId = EntityId.New(),
            DisplayName = "B", State = AgentState.Available, CreatedAt = DateTimeOffset.UtcNow,
        });
        var sut = CreateService(logger: loggers.CreateLogger<VoiceCallControlService>());

        await sut.BlindTransferAsync(
            TenantId, conv.ConversationId, new VoiceTransferTarget(kind, targetId.Value), CancellationToken.None);

        logs.Records.Should().ContainSingle().Which.Message.Should().Be(
            $"[VOICE-XFER] Conversation {conv.ConversationId.Value} blind-transferred to {loggedKind} {targetId.Value}");
    }

    [Fact]
    public async Task BlindTransferAsync_ShouldPreferResolvedTrunk_WhenExternalWithRouteResolver()
    {
        var conv = VoiceConversation();
        _conversations.GetByIdAsync(TenantId, conv.ConversationId, Arg.Any<CancellationToken>()).Returns(conv);
        var sut = CreateService(routes: new FakeRouteStore().Add(Tenant, Route(1, "+1555", trunkId: 1)));

        var outcome = await sut.BlindTransferAsync(
            TenantId, conv.ConversationId, new VoiceTransferTarget(VoiceTransferKind.External, "+15559998888"), CancellationToken.None);

        outcome.Accepted.Should().BeTrue();
        await _ami.Received().SendActionAsync(
            Arg.Is<SetVarAction>(v => v != null && v.Channel == CustomerChannel && v.Variable == "TRUNK" && v.Value == "t-1"),
            Arg.Any<CancellationToken>());
        await _ami.Received().SendActionAsync(
            Arg.Is<SetVarAction>(v => v != null && v.Channel == CustomerChannel && v.Variable == "TRUNK_HOST" && v.Value == "203.0.113.10"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task BlindTransferAsync_ShouldReturnNoTrunk_WhenExternalAndNoTrunkConfigured()
    {
        var conv = VoiceConversation();
        _conversations.GetByIdAsync(TenantId, conv.ConversationId, Arg.Any<CancellationToken>()).Returns(conv);
        var sut = CreateService(defaultTrunk: null);

        var outcome = await sut.BlindTransferAsync(
            TenantId, conv.ConversationId, new VoiceTransferTarget(VoiceTransferKind.External, "+15559998888"), CancellationToken.None);

        outcome.Error.Should().Be("no-trunk");
    }

    [Fact]
    public async Task BlindTransferAsync_ShouldRefuseTrunkNotDialable_WithoutAnyAmiAction_WhenTheMatchHostIsARange()
    {
        var conv = VoiceConversation();
        _conversations.GetByIdAsync(TenantId, conv.ConversationId, Arg.Any<CancellationToken>()).Returns(conv);
        var sut = CreateService(routes: new FakeRouteStore().Add(Tenant, Route(1, "+1555", trunkId: 5)));

        var outcome = await sut.BlindTransferAsync(
            TenantId, conv.ConversationId, new VoiceTransferTarget(VoiceTransferKind.External, "+15559998888"), CancellationToken.None);

        outcome.Accepted.Should().BeFalse();
        outcome.Error.Should().Be("trunk-not-dialable");
        outcome.TrunkId.Should().Be(5);
        _ami.ReceivedCalls().Should().BeEmpty("no SetVar or Redirect: the customer stays bridged with the agent");
    }
}
