using NexoraRent.Api.Auth;
using NexoraRent.Core;
using NexoraRent.Core.Platform;
using NexoraRent.Core.Tenancy;

namespace NexoraRent.Api.Endpoints;

/// <summary>
/// The company's view of platform support sessions (docs/adr/0009-platform-administration-and-support-access.md):
/// who from the platform opened one, why, when, in which mode, and how many requests it made.
/// Owners and administrators only; a support session never sees this list. Paged
/// (<c>page</c>, <c>limit</c>), so the whole history can be read.
/// </summary>
internal static class AdminSupportSessionEndpoints
{
    private const int DefaultLimit = 50;

    public static RouteGroupBuilder MapAdminSupportSessionEndpoints(this RouteGroupBuilder api)
    {
        api.MapGroup("/admin/support-sessions").WithTags("Admin: support sessions").RequireStaff(Permissions.SupportSessionsView)
            .MapGet("/", ListAsync)
            .WithName("AdminListSupportSessions");

        return api;
    }

    private static async Task<IResult> ListAsync(
        string? page, string? limit, RequestTenant tenant, ISupportSessionRepository repository, CancellationToken cancellationToken)
    {
        var paging = Paging.FromRaw(page, limit, DefaultLimit);
        var (sessions, total) = await repository.ListForCompanyAsync(tenant.Id, paging, cancellationToken);
        return Results.Ok(new
        {
            support_sessions = sessions,
            pagination = new
            {
                page = paging.Page,
                limit = paging.Limit,
                total,
                pages = (int)Math.Ceiling(total / (double)paging.Limit),
            },
        });
    }
}
