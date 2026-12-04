using NexoraRent.Api.Http;
using NexoraRent.Core.Platform;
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
/// <item>A platform user sends <c>X-Support-Session</c> instead (ADR 9): the tenant and the
/// permissions come from their open session, and every request is recorded.</item>
/// <item>A member limited to some branches (ADR 18) reaches only routes marked
/// <see cref="BranchAware{TBuilder}"/>; every other route refuses them.</item>
/// </list>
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

    /// <summary>
    /// Opens the route (or group) to members limited to some branches (ADR 18). Mark a route only
    /// once it filters what it reads and writes by <see cref="StaffContext.BranchIds"/>.
    /// </summary>
    public static TBuilder BranchAware<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(BranchAwareMetadata.Instance);

    /// <summary>
    /// A branch-aware route about one booking, named by the route value <paramref name="routeValue"/>:
    /// a scoped member gets 404 unless it is picked up or returned at one of their branches.
    /// </summary>
    public static TBuilder ScopedToReservation<TBuilder>(this TBuilder builder, string routeValue)
        where TBuilder : IEndpointConventionBuilder =>
        builder.ScopedTo(routeValue, "Reservation not found", (scopes, tenantId, id, branchIds, cancellationToken) =>
            scopes.ReservationInScopeAsync(tenantId, id, branchIds, cancellationToken));

    /// <summary>
    /// A branch-aware route about one car: a scoped member gets 404 unless the car is based at one of
    /// their branches (its home branch, ADR 16). A car without a home branch belongs to the whole company.
    /// </summary>
    public static TBuilder ScopedToCar<TBuilder>(this TBuilder builder, string routeValue)
        where TBuilder : IEndpointConventionBuilder =>
        builder.ScopedTo(routeValue, "Car not found", (scopes, tenantId, id, branchIds, cancellationToken) =>
            scopes.CarInScopeAsync(tenantId, id, branchIds, cancellationToken));

    /// <summary>A branch-aware route about one delivery: 404 for a scoped member unless its booking is in their scope.</summary>
    public static TBuilder ScopedToDelivery<TBuilder>(this TBuilder builder, string routeValue)
        where TBuilder : IEndpointConventionBuilder =>
        builder.ScopedTo(routeValue, "Delivery not found", (scopes, tenantId, id, branchIds, cancellationToken) =>
            scopes.DeliveryInScopeAsync(tenantId, id, branchIds, cancellationToken));

    private static TBuilder ScopedTo<TBuilder>(this TBuilder builder, string routeValue, string notFound, ScopeCheck inScope)
        where TBuilder : IEndpointConventionBuilder
    {
        builder.BranchAware();
        builder.AddEndpointFilter(new ScopeFilter(routeValue, notFound, inScope));
        return builder;
    }

    private delegate Task<bool> ScopeCheck(
        IBranchScopeRepository scopes, string tenantId, string id, IReadOnlyList<string> branchIds, CancellationToken cancellationToken);

    internal static StaffContext? Get(HttpContext context) => context.Items[ContextItem] as StaffContext;

    private static readonly IResult AdminRequired = ErrorHandling.Error(StatusCodes.Status403Forbidden, "Admin access required");

    private static readonly IResult BranchLimited = ErrorHandling.Error(
        StatusCodes.Status403Forbidden, "Your access is limited to some branches; this covers the whole company");

    private sealed class BranchAwareMetadata
    {
        public static readonly BranchAwareMetadata Instance = new();
    }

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

            if (http.Request.Headers.ContainsKey(SupportSessions.Header))
            {
                return await SupportAsync(context, next, user.Id);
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

            var staff = new StaffContext(
                membership.TenantId, membership.MembershipId, RolePermissions.For(membership.Roles), BranchIds: membership.BranchIds);
            if (permission is not null && !staff.Has(permission))
            {
                return AdminRequired;
            }

            // Deny by default: a route serves scoped members only once it is marked branch-aware.
            if (staff.IsScoped && http.GetEndpoint()?.Metadata.GetMetadata<BranchAwareMetadata>() is null)
            {
                return BranchLimited;
            }

            http.Items[ContextItem] = staff;
            return await next(context);
        }

        /// <summary>
        /// A platform user working in a company through a support session (ADR 9). The company and
        /// the permissions come from the session, not from a membership. The request is recorded
        /// before it runs, refused ones included; without the record it does not run. Its status
        /// is added once the response is sent.
        /// </summary>
        private async ValueTask<object?> SupportAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next, string userId)
        {
            var http = context.HttpContext;
            if (http.Request.Headers.ContainsKey(TenantHeader))
            {
                return ErrorHandling.Error(StatusCodes.Status400BadRequest, $"Send either {TenantHeader} or {SupportSessions.Header}, not both");
            }

            var sessionId = http.Request.Headers[SupportSessions.Header].ToString();
            var sessions = http.RequestServices.GetRequiredService<ISupportSessionRepository>();
            var session = Guid.TryParse(sessionId, out _)
                ? await sessions.FindOpenAsync(sessionId, userId, http.RequestAborted)
                : null;
            if (session is null)
            {
                return SessionClosed;
            }

            // The platform role is read again on every request, so revoking it ends the access at once.
            var roles = await http.RequestServices.GetRequiredService<IPlatformStaffRepository>().ListRolesAsync(userId, http.RequestAborted);
            if (!PlatformRoles.PermissionsFor(roles).Contains(SupportSessions.PermissionFor(session.Mode)))
            {
                return SessionClosed;
            }

            // Platform access needs a two-factor session (ADR 10); not recorded, the request never ran.
            if (!http.SignedInWithMfa())
            {
                return PlatformAccess.MfaRequired;
            }

            var path = http.Request.Path.Add(http.Request.QueryString).ToString();
            var eventId = await sessions.RecordRequestAsync(session, userId, http.TraceIdentifier, http.Request.Method, path, http.RequestAborted);
            http.Response.OnCompleted(() => SetStatusAsync(http, sessions, eventId));

            var staff = new StaffContext(session.TenantId, MembershipId: null, SupportSessions.PermissionsFor(session.Mode), session.Id);
            if (permission is not null && !staff.Has(permission))
            {
                return AdminRequired;
            }

            http.Items[ContextItem] = staff;
            return await next(context);
        }

        private static async Task SetStatusAsync(HttpContext http, ISupportSessionRepository sessions, long eventId)
        {
            try
            {
                await sessions.SetRequestStatusAsync(eventId, http.Response.StatusCode, CancellationToken.None);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // The request itself is already recorded; only its status is missing.
                http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(StaffAccess))
                    .LogError(exception, "Support session request {EventId} status could not be recorded", eventId);
            }
        }
    }

    private sealed class ScopeFilter(string routeValue, string notFound, ScopeCheck inScope) : IEndpointFilter
    {
        public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
        {
            var http = context.HttpContext;
            var staff = Get(http) ?? throw new InvalidOperationException("A branch-scoped route needs RequireStaff first.");
            if (staff.BranchIds is not { } branchIds)
            {
                return await next(context);
            }

            var id = http.Request.RouteValues[routeValue] as string;
            var allowed = id is not null && await inScope(
                http.RequestServices.GetRequiredService<IBranchScopeRepository>(), staff.TenantId, id, branchIds, http.RequestAborted);

            // As for another company's record: whether it exists is not told.
            return allowed ? await next(context) : ErrorHandling.Error(StatusCodes.Status404NotFound, notFound);
        }
    }

    private static readonly IResult SessionClosed = ErrorHandling.Error(StatusCodes.Status403Forbidden, "Support session is not open");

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
