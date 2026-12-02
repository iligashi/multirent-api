using NexoraRent.Api.Http;
using NexoraRent.Core.Platform;

namespace NexoraRent.Api.Auth;

/// <summary>
/// Access to the platform area, <c>/api/v1/platform/*</c> (docs/adr/0009-platform-administration-and-support-access.md).
/// <list type="number">
/// <item>The access token is checked first: 401 with the <c>authenticate</c> messages.</item>
/// <item><see cref="RequirePlatform"/> on the route group reads the user's platform roles from the
/// database on every request. No role, or a customer token: 403 "Platform access required".</item>
/// <item>The session must have begun with a second factor (docs/adr/0010-staff-mfa.md): 403
/// <c>mfa_required</c>, checked after the role so it tells nothing to anyone else.</item>
/// <item><see cref="RequirePlatformPermission"/> on an endpoint checks a named platform permission.</item>
/// </list>
/// A platform request runs in no tenant. Tenant memberships count for nothing here, and platform
/// roles count for nothing on tenant routes (<see cref="StaffAccess"/>).
/// </summary>
internal static class PlatformAccess
{
    private const string ContextItem = "nexora.platform_context";

    private static readonly IResult PlatformRequired = ErrorHandling.Error(StatusCodes.Status403Forbidden, "Platform access required");

    /// <summary>A platform user whose session did not begin with a second factor (ADR 10).</summary>
    internal static readonly IResult MfaRequired = ErrorHandling.Error(StatusCodes.Status403Forbidden, "Two-factor sign-in required", "mfa_required");

    /// <summary>A platform route group: the user holds a platform role, and <paramref name="permission"/> when one is given.</summary>
    public static RouteGroupBuilder RequirePlatform(this RouteGroupBuilder group, string? permission = null)
    {
        group.RequireAuthorization().AddEndpointFilter(new PlatformFilter(permission));
        return group;
    }

    /// <summary>A platform permission this endpoint needs on top of its group's.</summary>
    public static RouteHandlerBuilder RequirePlatformPermission(this RouteHandlerBuilder endpoint, string permission) =>
        endpoint.AddEndpointFilter((context, next) =>
            Get(context.HttpContext)?.Has(permission) == true ? next(context) : ValueTask.FromResult<object?>(PlatformRequired));

    /// <summary>The platform context of a request behind <see cref="RequirePlatform"/>.</summary>
    public static PlatformContext Platform(this HttpContext context) =>
        Get(context) ?? throw new InvalidOperationException("No platform context: the route is not behind RequirePlatform.");

    private static PlatformContext? Get(HttpContext context) => context.Items[ContextItem] as PlatformContext;

    private sealed class PlatformFilter(string? permission) : IEndpointFilter
    {
        public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
        {
            var http = context.HttpContext;
            var user = http.CurrentUser();
            if (user is null)
            {
                return ErrorHandling.Error(StatusCodes.Status401Unauthorized, "Authentication required");
            }

            // A customer account is never platform staff, whatever its id.
            if (user.IsCustomer)
            {
                return PlatformRequired;
            }

            var roles = await http.RequestServices.GetRequiredService<IPlatformStaffRepository>().ListRolesAsync(user.Id, http.RequestAborted);
            var platform = new PlatformContext(user.Id, roles, PlatformRoles.PermissionsFor(roles));
            if (platform.Permissions.Count == 0 || (permission is not null && !platform.Has(permission)))
            {
                return PlatformRequired;
            }

            if (!http.SignedInWithMfa())
            {
                return MfaRequired;
            }

            http.Items[ContextItem] = platform;
            return await next(context);
        }
    }
}
