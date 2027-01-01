namespace Verbara.Platform.Core.Tests;

/// <summary>The API answers this code as the title and this message as the detail, and the console shows the detail.</summary>
public sealed class TenantHasChildrenExceptionTests
{
    [Fact]
    public void Constructor_ShouldCarryTheCodeAndSayWhatToDo_WhenGivenATenant()
    {
        PlatformException refusal = new TenantHasChildrenException("reseller");

        refusal.Code.Should().Be("tenant-has-children");
        refusal.Message.Should().Be("Tenant 'reseller' has child tenants that are not deleted. Delete them first.");
    }
}
