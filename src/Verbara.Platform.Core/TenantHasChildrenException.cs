namespace Verbara.Platform.Core;

/// <summary>
/// Thrown when a tenant would move to <c>Deleted</c> while a direct child of it has another status. Such a child can
/// still be served again, and it would be left under a deleted parent.
/// </summary>
public sealed class TenantHasChildrenException(string tenantId)
    : PlatformException(ErrorCode, $"Tenant '{tenantId}' has child tenants that are not deleted. Delete them first.")
{
    /// <summary>The code of this refusal: the title of the problem body the API answers.</summary>
    public const string ErrorCode = "tenant-has-children";
}
