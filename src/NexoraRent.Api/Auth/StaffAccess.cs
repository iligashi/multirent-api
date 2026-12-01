using NexoraRent.Api.Http;
using NexoraRent.Core.Tenancy;

namespace NexoraRent.Api.Auth;

/// <summary>
/// Access to the staff (admin) area (docs/adr/0005-tenant-resolution.md, 0006-rbac-permissions.md).
/// <list type="number">
/// <item>The access token is checked first: 401 with the <c>authenticate</c> messages.</item>
/// <item><see cref="RequireStaff"/> on the route group resolves the tenant: the user's active
/// memberships are read from the database on every request; the <c>X-Tenant-Id</c> header picks one,
/// and may be left out when there is only one. No usable membership: 403 "Admin access required".</item>
/// <item><see cref="RequirePermission"/> on an endpoint checks a named permission of that membership:
/// 403 "Manager access required", the message managers-only routes had before.</item>
/// </list>
/// Until repositories filter by tenant, only the tenant that owns the existing data is usable
/// (<see cref="IDataTenant"/>); any other gives 403 "This company is not available yet".
/// The resolved <see cref="StaffContext"/> is available to endpoints through
/// <see cref="StaffAccessExtensions.Staff"/>.
/// </summary>
internal static class StaffAccess
{
    public const string TenantHeader = "X-Tenant-Id";
    private const string ContextItem = "nexora.staff_context";

    /// <summary>
    /// A staff route group: an active membership in the request's tenant, holding
    /// <paramref name="permission"/> when one is given (the group's read permission).
    /// </summary>
    public static RouteGroupBuilder RequireStaff(this RouteGroupBuilder group, string? permission = null)
    {
        group.RequireAuthorization().AddEndpointFilter(new StaffFilter(permission));
        return group;
    }

    /// <summary>A permission this endpoint needs on top of its group's.</summary>
    public static RouteHandlerBuilder RequirePermission(this RouteHandlerBuilder endpoint, string permission, string message = "Manager access required") =>
        endpoint.AddEndpointFilter(new PermissionFilter(permission, message));

    internal static StaffContext? Get(HttpContext context) => context.Items[ContextItem] as StaffContext;

    private static readonly IResult AdminRequired = ErrorHandling.Error(StatusCodes.Status403Forbidden, "Admin access required");
    private static readonly IResult CompanyNotAvailable = ErrorHandling.Error(StatusCodes.Status403Forbidden, "This company is not available yet");

    private sealed class StaffFilter(string? permission) : IEndpointFilter
    {
        public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
        {
            var http = context.HttpContext;
            var user = http.CurrentUser();
            if (user is null)
            {
                return ErrorHandling.Error(StatusCodes.Status401Unauthorized, "Authentication required");
            }

            // A customer account is never staff, whatever its id (migrated customers kept their users id).
            if (user.IsCustomer)
            {
                return AdminRequired;
            }

            var memberships = await http.RequestServices.GetRequiredService<IMembershipRepository>()
                .ListActiveAsync(user.Id, http.RequestAborted);

            var requested = http.Request.Headers[TenantHeader].ToString();
            StaffMembership? membership;
            if (requested.Length > 0)
            {
                membership = memberships.FirstOrDefault(candidate => string.Equals(candidate.TenantId, requested, StringComparison.Ordinal));
            }
            else if (memberships.Count > 1)
            {
                return ErrorHandling.Error(StatusCodes.Status400BadRequest, $"Choose a company with the {TenantHeader} header");
            }
            else
            {
                membership = memberships.Count == 1 ? memberships[0] : null;
            }

            if (membership is null)
            {
                return AdminRequired;
            }

            // Transitional (IDataTenant): repositories do not filter by tenant yet.
            var dataTenant = await http.RequestServices.GetRequiredService<IDataTenant>().IdAsync(http.RequestAborted);
            if (!string.Equals(membership.TenantId, dataTenant, StringComparison.Ordinal))
            {
                return CompanyNotAvailable;
            }

            var staff = new StaffContext(membership.TenantId, membership.MembershipId, RolePermissions.For(membership.Roles));
            if (permission is not null && !staff.Has(permission))
            {
                return AdminRequired;
            }

            http.Items[ContextItem] = staff;
            return await next(context);
        }
    }

    private sealed class PermissionFilter(string permission, string message) : IEndpointFilter
    {
        public ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next) =>
            Get(context.HttpContext)?.Has(permission) == true
                ? next(context)
                : ValueTask.FromResult<object?>(ErrorHandling.Error(StatusCodes.Status403Forbidden, message));
    }
}

internal static class StaffAccessExtensions
{
    /// <summary>The tenant and permissions of a staff request; set on every route behind <see cref="StaffAccess.RequireStaff"/>.</summary>
    public static StaffContext Staff(this HttpContext context) =>
        StaffAccess.Get(context) ?? throw new InvalidOperationException("No staff context: the route is not behind RequireStaff.");

    /// <summary>The staff context when there is one (the audit log runs for requests that were refused, too).</summary>
    public static StaffContext? StaffOrNull(this HttpContext context) => StaffAccess.Get(context);
}
