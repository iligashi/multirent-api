using NexoraRent.Api.Auth;

namespace NexoraRent.Api.Endpoints;

/// <summary>
/// The platform area (docs/adr/0009-platform-administration-and-support-access.md): runs in no
/// tenant, open only to users with a platform role. Company management arrives in the next step.
/// </summary>
internal static class PlatformEndpoints
{
    public static RouteGroupBuilder MapPlatformEndpoints(this RouteGroupBuilder api)
    {
        var platform = api.MapGroup("/platform").WithTags("Platform").RequirePlatform();

        // The caller's platform roles and permissions, for the admin app to show the platform area.
        platform.MapGet("/me", (HttpContext context) =>
            {
                var access = context.Platform();
                return Results.Ok(new { roles = access.Roles, permissions = access.Permissions.Order(StringComparer.Ordinal) });
            })
            .WithName("PlatformMe");

        return api;
    }
}
