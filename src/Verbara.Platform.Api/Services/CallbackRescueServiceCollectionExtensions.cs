using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Verbara.Platform.Api.Health;
using Verbara.Platform.Api.Services.OutboundTrunk;
using Verbara.Platform.Audit;
using Verbara.Platform.Conversations;
using Verbara.Platform.Conversations.Services;
using Verbara.Platform.Core;
using Verbara.Platform.Identity;
using Verbara.Platform.Queues;
using Verbara.Platform.Queues.Services;
using Verbara.Sdk.Live.Server;
using Verbara.Sdk.Pro.Cluster.Leadership;
using Verbara.Sdk.Pro.Dialer.Execution;
using Verbara.Sdk.Pro.MultiTenant;
using Verbara.Sdk.Sessions.Manager;

namespace Verbara.Platform.Api.Services;

/// <summary>The W5b voice callback rescue's registrations, called from the voice-AMI block of the composition root.</summary>
internal static class CallbackRescueServiceCollectionExtensions
{
    /// <summary>
    /// Registers the rescue's dial-outcome observer, its originator and its leader-gated worker. Only a voice-AMI pod calls
    /// this: the originator needs Pro's originate executor and the trunk resolver registered there, and voice itself
    /// requires the cluster connection.
    /// </summary>
    public static IServiceCollection AddCallbackRescue(this IServiceCollection services)
    {
        // rescue-callback-follows-the-dial-outcome (design D1, D2, D11): the observer reads each rescue dial's outcome from
        // the primary AMI connection, subscribing on its first dial (nothing at host start), and hands it to the outcome
        // applier, which also decides the deadline and the escalations for the worker.
        services.AddSingleton<IRescueCallLiveness>(sp => new SessionRescueCallLiveness(
            sp.GetRequiredService<ICallSessionManager>(),
            sp.GetRequiredService<VerbaraServerPool>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<SessionRescueCallLiveness>>()));
        services.AddSingleton(sp => new CallbackRescueOutcomeApplier(
            sp.GetRequiredService<IConversationStore>(),
            sp.GetRequiredService<ITenantAuthConfigStore>(),
            sp.GetRequiredService<IAuditService>(),
            sp.GetRequiredService<PlatformEventBus>(),
            sp.GetRequiredService<IRescueCallLiveness>(),
            sp.GetRequiredService<IOptions<VoiceRescueOptions>>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<CallbackRescueOutcomeApplier>>()));
        services.TryAddSingleton<IRescueDialOutcomeSink>(sp => sp.GetRequiredService<CallbackRescueOutcomeApplier>());
        services.AddSingleton(sp => new RescueDialOutcomeObserver(
            sp.GetRequiredService<VerbaraServerPool>(),
            sp.GetRequiredService<IRescueDialOutcomeSink>(),
            sp.GetRequiredService<IOptions<VoiceRescueOptions>>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<RescueDialOutcomeObserver>>()));
        services.AddSingleton<IRescueDialRegistry>(sp => sp.GetRequiredService<RescueDialOutcomeObserver>());

        // W5b voice caller-rescue: originates a callback to a dropped customer into their origin queue at the front
        // (QUEUE_PRIO). Reuses the same originate executor + trunk resolver as click-to-dial. NOT leader-gated here — the
        // leader-gated CallbackRescueWorker holds the AMI-owner lease and invokes it.
        services.AddSingleton<ICallbackOriginator>(sp => new CallbackOriginator(
            sp.GetRequiredService<IConversationStore>(),
            sp.GetRequiredService<IQueueStore>(),
            sp.GetRequiredService<ITenantStore>(),
            sp.GetRequiredService<IContactIdentityResolver>(),
            sp.GetRequiredService<OriginateExecutorBase>(),
            sp.GetRequiredService<DialableTrunkResolver>(),
            sp.GetRequiredService<IRescueDialRegistry>(),
            sp.GetRequiredService<IClock>(),
            sp.GetRequiredService<ILogger<CallbackOriginator>>()));

        // W5b — leader-gated voice callback-rescue worker: the leader gate inside SweepOnceAsync ensures exactly one pod
        // originates rescue callbacks cluster-wide. Mirrors the W5 worker, but voice-gated.
        services.AddHostedService(sp => new CallbackRescueWorker(
            sp.GetRequiredService<IConversationStore>(),
            sp.GetRequiredService<ICallbackOriginator>(),
            sp.GetRequiredService<IRescueDialRegistry>(),
            sp.GetRequiredService<CallbackRescueOutcomeApplier>(),
            sp.GetRequiredService<ITenantAuthConfigStore>(),
            sp.GetRequiredService<IAgentLivenessStore>(),
            sp.GetRequiredService<IAgentStore>(),
            sp.GetRequiredService<IVoiceConnectionStatus>(),
            sp.GetRequiredService<IOptions<VoiceRescueOptions>>(),
            sp.GetRequiredKeyedService<IClusterLeader>(CallbackRescueLeaderResources.Sweep),
            sp.GetRequiredService<ILogger<CallbackRescueWorker>>(),
            sp.GetRequiredService<TimeProvider>()));
        return services;
    }
}
