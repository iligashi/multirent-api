using NexoraRent.Api.Auth;
using NexoraRent.Core.Platform;
using NexoraRent.Core.Tenancy;

namespace NexoraRent.Api.Endpoints;

/// <summary>
/// The company's view of platform support sessions (docs/adr/0009-platform-administration-and-support-access.md):
/// who from the platform opened one, why, when, in which mode, and how many requests it made.
/// Owners and administrators only; a support session never sees this list.
/// </summary>
internal static class AdminSupportSessionEndpoints
{
    private const int Limit = 100;

    public static RouteGroupBuilder MapAdminSupportSessionEndpoints(this RouteGroupBuilder api)
    {
        api.MapGroup("/admin/support-sessions").WithTags("Admin: support sessions").RequireStaff(Permissions.SupportSessionsView)
            .MapGet("/", ListAsync)
            .WithName("AdminListSupportSessions");

        return api;
    }

    private static async Task<IResult> ListAsync(RequestTenant tenant, ISupportSessionRepository repository, CancellationToken cancellationToken) =>
        Results.Ok(new { support_sessions = await repository.ListForCompanyAsync(tenant.Id, Limit, cancellationToken) });
}
