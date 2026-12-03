using NexoraRent.Api.Auth;
using NexoraRent.Core.Catalog;
using NexoraRent.Core.Tenancy;

namespace NexoraRent.Api.Endpoints;

/// <summary>
/// <c>GET /locations</c> and <c>GET /extras</c>, used by the reservation form: in the store, and
/// under <c>/admin</c> for staff, in the company of their <c>X-Tenant-Id</c>.
/// </summary>
internal static class CatalogEndpoints
{
    public static RouteGroupBuilder MapCatalogEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/locations", async (RequestTenant tenant, ICatalogRepository catalog, CancellationToken cancellationToken) =>
                Results.Ok(new { locations = await catalog.ListActiveLocationsAsync(tenant.Id, cancellationToken) }))
            .RequireStorefront()
            .WithTags("Catalog")
            .WithName("ListLocations");

        api.MapGet("/extras", async (RequestTenant tenant, ICatalogRepository catalog, CancellationToken cancellationToken) =>
                Results.Ok(new { extras = await catalog.ListActiveExtrasAsync(tenant.Id, cancellationToken) }))
            .RequireStorefront()
            .WithTags("Catalog")
            .WithName("ListExtras");

        var admin = api.MapGroup("/admin").WithTags("Admin: catalog").RequireStaff();
        admin.MapGet("/locations", async (RequestTenant tenant, ICatalogRepository catalog, CancellationToken cancellationToken) =>
                Results.Ok(new { locations = await catalog.ListActiveLocationsAsync(tenant.Id, cancellationToken) }))
            .RequirePermission(Permissions.ReservationsRead)
            .WithName("AdminListLocations");
        admin.MapGet("/extras", async (RequestTenant tenant, ICatalogRepository catalog, CancellationToken cancellationToken) =>
                Results.Ok(new { extras = await catalog.ListActiveExtrasAsync(tenant.Id, cancellationToken) }))
            .RequirePermission(Permissions.ReservationsRead)
            .WithName("AdminListExtras");

        return api;
    }
}
