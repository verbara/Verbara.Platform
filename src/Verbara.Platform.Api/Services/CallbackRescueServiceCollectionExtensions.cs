using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Verbara.Platform.Api.Services.OutboundTrunk;
using Verbara.Platform.Conversations;
using Verbara.Platform.Conversations.Services;
using Verbara.Platform.Core;
using Verbara.Platform.Queues;
using Verbara.Sdk.Live.Server;
using Verbara.Sdk.Pro.Dialer.Execution;
using Verbara.Sdk.Pro.MultiTenant;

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
        // rescue-callback-follows-the-dial-outcome (design D1): the observer reads each rescue dial's outcome from the
        // primary AMI connection, subscribing on its first dial (nothing at host start). Its sink is the outcome
        // application (task 2.4); until that lands, the unapplied sink keeps today's behaviour.
        services.TryAddSingleton<IRescueDialOutcomeSink, UnappliedRescueDialOutcomeSink>();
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
        services.AddHostedService<CallbackRescueWorker>();
        return services;
    }
}
