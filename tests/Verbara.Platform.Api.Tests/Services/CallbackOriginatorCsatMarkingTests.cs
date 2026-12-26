using Verbara.Platform.Api.Services;
using Verbara.Platform.Conversations;
using Verbara.Platform.Conversations.Services;
using Verbara.Platform.Core;
using Verbara.Platform.Queues;
using Verbara.Platform.Storage.InMemory;
using Verbara.Sdk;
using Verbara.Sdk.Ami.Actions;
using Verbara.Sdk.Pro.Dialer.Execution;
using Verbara.Sdk.Pro.MultiTenant;
using OriginateResult = Verbara.Sdk.Pro.Dialer.Execution.OriginateResult;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;
using static Verbara.Platform.Api.Tests.OutboundTrunk.TrunkFakes;
using Verbara.Platform.Api.Tests.OutboundTrunk;

namespace Verbara.Platform.Api.Tests.Services;

/// <summary>
/// csat-reaches-the-customer task 2.2 (spec "Calls on a CSAT queue are marked at queue entry"): a rescue callback is
/// originated into <c>[stasis-queue]</c> marked with <c>CSAT_OFFER=1</c> and <c>CSAT_QOPTS=c</c> when its origin queue
/// has CSAT enabled, and with neither variable otherwise (the spec's scenario "Call on a queue without CSAT is not
/// marked" is the callback case).
/// </summary>
public sealed class CallbackOriginatorCsatMarkingTests
{
    private const string Tenant = "t1";
    private static readonly TenantId TenantId = new(Tenant);

    private readonly InMemoryConversationStore _store = new();
    private readonly IQueueStore _queues = Substitute.For<IQueueStore>();
    private readonly ITenantStore _tenants = Substitute.For<ITenantStore>();
    private readonly IContactIdentityResolver _contacts = Substitute.For<IContactIdentityResolver>();
    private readonly IClock _clock = Substitute.For<IClock>();
    private readonly EntityId _queueId = EntityId.New();

    public CallbackOriginatorCsatMarkingTests()
    {
        _clock.UtcNow.Returns(DateTimeOffset.UnixEpoch);
        _tenants.GetAsync(Tenant, Arg.Any<CancellationToken>())
            .Returns(new Tenant { TenantId = Tenant, Name = "T1", Options = new TenantOptions() });
        _contacts.ResolveAsync(TenantId, Arg.Any<ChannelAddress>(), Arg.Any<CancellationToken>())
            .Returns(new Contact { ContactId = EntityId.New(), TenantId = TenantId, CreatedAt = DateTimeOffset.UnixEpoch });
    }

    private async Task<OriginateAction> OriginateAsync(CsatConfig? csat)
    {
        _queues.GetByIdAsync(TenantId, _queueId, Arg.Any<CancellationToken>())
            .Returns(new Queue { QueueId = _queueId, TenantId = TenantId, Name = "Support", Csat = csat, CreatedAt = DateTimeOffset.UnixEpoch });
        var executor = new CapturingOriginateExecutor();
        var originator = new CallbackOriginator(
            _store, _queues, _tenants, _contacts, executor,
            Resolver(null, new FakeTrunkStore().Add(Tenant, IpTrunk(7, "pstn-default", "198.51.100.7")), "pstn-default"),
            new RecordingRescueDialRegistry(), _clock, NullLogger<CallbackOriginator>.Instance);

        var resolution = await originator.ResolveRescueDialAsync(
            TenantId, EntityId.New(), "+15551234567", _queueId, CancellationToken.None);
        var sent = await originator.SendRescueDialAsync(
            resolution.Plan!, EntityId.New(), 1, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddMinutes(1), CancellationToken.None);

        sent.State.Should().Be(RescueDialSendState.Accepted);
        executor.Action.Should().NotBeNull();
        executor.Action!.Context.Should().Be("stasis-queue");
        return executor.Action;
    }

    private static string? VarOf(OriginateAction action, string name) =>
        ((IHasExtraFields)action).GetExtraFields()
            .Select(kv => kv.Value)
            .FirstOrDefault(v => v.StartsWith(name + "=", StringComparison.Ordinal))?[(name.Length + 1)..];

    [Fact]
    public async Task SendRescueDialAsync_ShouldMarkTheCall_WhenTheOriginQueueHasCsatEnabled()
    {
        var action = await OriginateAsync(new CsatConfig(true, null, 100));

        VarOf(action, "CSAT_OFFER").Should().Be("1");
        VarOf(action, "CSAT_QOPTS").Should().Be("c");
        VarOf(action, "QUEUE_NAME").Should().Be("t1-Support");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(null)]
    public async Task SendRescueDialAsync_ShouldNotMarkTheCall_WhenTheOriginQueueHasNoCsat(bool? enabled)
    {
        var action = await OriginateAsync(enabled is null ? null : new CsatConfig(enabled.Value, null, 100));

        VarOf(action, "CSAT_OFFER").Should().BeNull();
        VarOf(action, "CSAT_QOPTS").Should().BeNull();
        VarOf(action, "QUEUE_NAME").Should().Be("t1-Support");
    }

    private sealed class CapturingOriginateExecutor : OriginateExecutorBase
    {
        public OriginateAction? Action { get; private set; }

        protected override ValueTask<OriginateResult> ExecuteCoreAsync(OriginateAction action, string nodeId, CancellationToken ct)
        {
            Action = action;
            return ValueTask.FromResult(new OriginateResult(true, "act-1", null));
        }
    }
}
