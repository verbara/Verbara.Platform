using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Core.Tests;

/// <summary>tenants-with-a-payment-warning-are-served (design D1): the statuses at which a tenant is served.</summary>
public sealed class TenantServingTests
{
    [Fact]
    public void IsServed_ShouldHoldForEveryStatusButTheRefusedOnes_WhenEveryStatusIsAsked()
    {
        Enum.GetValues<TenantStatus>().Where(TenantServing.IsServed).Should().BeEquivalentTo(
            [TenantStatus.Active, TenantStatus.Warning, TenantStatus.Degraded]);
    }

    [Fact]
    public void IsServed_ShouldHold_WhenTheStatusIsUnknown()
    {
        TenantServing.IsServed((TenantStatus)999).Should().BeTrue("the request middleware serves a status it does not know");
    }
}
