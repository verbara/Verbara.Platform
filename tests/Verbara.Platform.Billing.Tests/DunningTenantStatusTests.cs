using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Billing.Tests;

/// <summary>
/// The status a dunning write gives a tenant, for every worst stage before the write, every worst stage after it and
/// every stored status.
/// </summary>
public class DunningTenantStatusTests
{
    // The stored statuses, in the order of the columns of the table below.
    private const string Statuses = "AWDSPX";

    // One letter per stored status: the status written, or '-' for none.
    // A Active (as a worst stage: nothing is open), W Warning, D Degraded, S Suspended, P PendingDeletion, X Deleted.
    [Theory]
    //          stored: AWDSPX
    [InlineData('A', 'A', "------")]
    [InlineData('A', 'W', "W-----")]
    [InlineData('A', 'D', "DD----")]
    [InlineData('A', 'S', "SSS---")]
    [InlineData('A', 'P', "PPPP--")]
    [InlineData('W', 'A', "-AAAA-")]
    [InlineData('W', 'W', "------")]
    [InlineData('W', 'D', "DD----")]
    [InlineData('W', 'S', "SSS---")]
    [InlineData('W', 'P', "PPPP--")]
    [InlineData('D', 'A', "-AAAA-")]
    [InlineData('D', 'W', "--W---")]
    [InlineData('D', 'D', "------")]
    [InlineData('D', 'S', "SSS---")]
    [InlineData('D', 'P', "PPPP--")]
    [InlineData('S', 'A', "-AAAA-")]
    [InlineData('S', 'W', "--WW--")]
    [InlineData('S', 'D', "---D--")]
    [InlineData('S', 'S', "------")]
    [InlineData('S', 'P', "PPPP--")]
    [InlineData('P', 'A', "-AAAA-")]
    [InlineData('P', 'W', "--WWW-")]
    [InlineData('P', 'D', "---DD-")]
    [InlineData('P', 'S', "----S-")]
    [InlineData('P', 'P', "------")]
    public void Decide_ShouldAnswerTheTable_WhenTheWorstStageGoesFromOneToAnother(char before, char after, string written)
    {
        var answers = Statuses.Select(stored =>
            DunningTenantStatus.Decide(Status(stored), Open(before), Open(after)) is { } status ? Letter(status) : '-');

        string.Concat(answers).Should().Be(written);
    }

    [Fact]
    public void Decide_ShouldLookOnlyAtTheWorstStage_WhenSeveralRecordsAreOpen()
    {
        TenantStatus[] before = [TenantStatus.Warning, TenantStatus.Suspended, TenantStatus.Degraded];

        DunningTenantStatus.Decide(TenantStatus.Suspended, before, [TenantStatus.Warning, TenantStatus.Degraded])
            .Should().Be(TenantStatus.Degraded);
        DunningTenantStatus.Decide(TenantStatus.Suspended, before, [TenantStatus.Suspended, TenantStatus.Degraded])
            .Should().BeNull("a lighter record left, and the worst one did not");
        DunningTenantStatus.Decide(TenantStatus.Suspended, before, [.. before, TenantStatus.PendingDeletion])
            .Should().Be(TenantStatus.PendingDeletion);
    }

    [Fact]
    public void LightToWorst_ShouldPlaceEveryStatusButDeleted_WhenComparedWithTheEnum()
    {
        DunningTenantStatus.LightToWorst.Should().Equal(
            TenantStatus.Active, TenantStatus.Warning, TenantStatus.Degraded, TenantStatus.Suspended, TenantStatus.PendingDeletion);
        DunningTenantStatus.LightToWorst.Append(TenantStatus.Deleted).Should().BeEquivalentTo(
            Enum.GetValues<TenantStatus>(), "a status added to the enum needs a place in the order");
        DunningTenantStatus.LightToWorst.Should().NotBeInAscendingOrder("the enum's numbers are not the order");
    }

    [Fact]
    public void Decide_ShouldThrow_WhenAnOpenRecordsStageHasNoPlaceInTheOrder()
    {
        var act = () => DunningTenantStatus.Decide(TenantStatus.Active, [], [TenantStatus.Warning, TenantStatus.Deleted]);

        act.Should().Throw<InvalidDataException>().WithMessage("*Deleted*");
    }

    private static TenantStatus[] Open(char worst) => worst == 'A' ? [] : [Status(worst)];

    private static TenantStatus Status(char letter) => letter switch
    {
        'A' => TenantStatus.Active,
        'W' => TenantStatus.Warning,
        'D' => TenantStatus.Degraded,
        'S' => TenantStatus.Suspended,
        'P' => TenantStatus.PendingDeletion,
        _ => TenantStatus.Deleted,
    };

    private static char Letter(TenantStatus status) => status == TenantStatus.Deleted ? 'X' : status.ToString()[0];
}
