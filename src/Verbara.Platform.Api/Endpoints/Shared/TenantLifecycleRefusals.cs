namespace Verbara.Platform.Api.Endpoints.Shared;

/// <summary>
/// The stable refusal codes of the tenant lifecycle (deleted-tenant-stays-deleted, design D1), in Platform's
/// <see cref="ErrorResponse"/> convention: <c>error</c> carries only a kebab-case machine code. A <c>Deleted</c>
/// tenant is terminal (Platform/ADR-0051, addendum 2026-12-12); <c>Suspended</c> is the reversible state.
/// </summary>
internal static class TenantLifecycleRefusals
{
    /// <summary>
    /// 409: the request would move a <c>Deleted</c> tenant to another status or open an invoice for it. Answered by
    /// <c>POST /management/tenants/{id}/activate</c>, <c>POST /management/tenants/{id}/suspend</c>,
    /// <c>PUT /management/tenants/{id}</c>, <c>POST /partner/customers/{customerId}/activate</c>,
    /// <c>POST /partner/customers/{customerId}/suspend</c>, <c>POST /management/invoices/generate</c>,
    /// <c>POST /management/invoices/{id}/issue</c>, <c>POST /management/invoices/{invoiceId}/pay</c>,
    /// <c>POST /partner/customers/{customerId}/invoices/generate</c> and
    /// <c>POST /setup</c> (a customer id that names a deleted tenant).
    /// </summary>
    public const string Deleted = "tenant-deleted";

    /// <summary>
    /// 400: <c>PUT /management/tenants/{id}</c> with <c>status</c> <c>Deleted</c> on a tenant that is not deleted.
    /// A tenant is deleted only through <c>DELETE /management/tenants/{id}</c>.
    /// </summary>
    public const string DeletedNotSettable = "tenant-status-deleted-not-settable";
}
