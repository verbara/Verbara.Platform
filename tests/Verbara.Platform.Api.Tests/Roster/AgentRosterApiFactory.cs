using Microsoft.Extensions.DependencyInjection;
using Verbara.Platform.Api.Tests.Conversations;
using Verbara.Platform.Core;
using Verbara.Platform.Identity;
using Verbara.Platform.Queues;
using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Api.Tests.Roster;

/// <summary>
/// supervisors-read-the-agent-roster: the transfer-target host (real role templates, real in-memory stores, real
/// account statuses, a recording account-status lookup) with what the roster reads besides: teams, and a second
/// Customer tenant whose agents a caller of the first must never see.
/// </summary>
public sealed class AgentRosterApiFactory : TransferTargetApiFactory
{
    /// <summary>A second Customer tenant, a sibling of the one every caller of this host signs in to.</summary>
    public const string OtherCustomerTenantId = "acct-status-globex";

    public static readonly TenantId OtherTenant = new(OtherCustomerTenantId);

    private readonly Lock _otherTenantLock = new();
    private bool _otherTenantSeeded;

    /// <summary>A team of the customer tenant with exactly this name.</summary>
    public Team SeedTeam(string name, TenantId? tenant = null)
    {
        var team = new Team
        {
            TeamId = EntityId.From($"team-{Guid.NewGuid():N}"),
            TenantId = tenant ?? Tenant,
            Name = name,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        using var scope = Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<ITeamStore>().SaveAsync(team, CancellationToken.None)
            .GetAwaiter().GetResult();
        return team;
    }

    /// <summary>
    /// An Active agent of <see cref="OtherCustomerTenantId"/>, created with the tenant itself the first time. Its
    /// agents stay when <see cref="TransferTargetApiFactory.ClearTargets"/> clears the customer tenant.
    /// </summary>
    public Agent SeedOtherTenantAgent(string displayName)
    {
        EnsureOtherTenant();
        var userId = $"globex-user-{Guid.NewGuid():N}";
        SaveUser(userId, OtherCustomerTenantId, UserRole.Agent, UserStatus.Active);
        var agent = new Agent
        {
            AgentId = EntityId.From($"globex-agent-{Guid.NewGuid():N}"),
            TenantId = OtherTenant,
            UserId = EntityId.From(userId),
            DisplayName = displayName,
            State = AgentState.Available,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        Save(agent);
        return agent;
    }

    /// <summary>Creates <see cref="OtherCustomerTenantId"/> as an active Customer tenant (once per host).</summary>
    public void EnsureOtherTenant()
    {
        lock (_otherTenantLock)
        {
            if (_otherTenantSeeded)
                return;

            using (var scope = Services.CreateScope())
            {
                scope.ServiceProvider.GetRequiredService<ITenantStore>().UpsertAsync(new Tenant
                {
                    TenantId = OtherCustomerTenantId,
                    Name = OtherCustomerTenantId,
                    Status = TenantStatus.Active,
                    Type = TenantType.Customer,
                    ParentTenantId = PlatformTenantId,
                }).AsTask().GetAwaiter().GetResult();
            }

            AuthenticatedPlatformApiFactory.SeedEnterpriseFeatureGate(Services, OtherCustomerTenantId);
            _otherTenantSeeded = true;
        }
    }
}
