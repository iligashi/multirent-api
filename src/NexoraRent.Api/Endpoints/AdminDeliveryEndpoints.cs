using NexoraRent.Api.Auth;
using NexoraRent.Api.Http;
using NexoraRent.Core;
using NexoraRent.Core.Deliveries;
using NexoraRent.Core.Tenancy;

namespace NexoraRent.Api.Endpoints;

/// <summary>
/// Ported from <c>server/src/routes/admin.delivery.routes.js</c>. Like Express, every route,
/// writes included, is open to staff, managers and owners. A member limited to some branches
/// (ADR 18) sees and changes only deliveries for bookings picked up or returned at them.
/// </summary>
internal static class AdminDeliveryEndpoints
{
    private const int DefaultLimit = 20;
    private const int LocationHistoryLimit = 100;
    private const string DeliveryNotFound = "Delivery not found";

    public static RouteGroupBuilder MapAdminDeliveryEndpoints(this RouteGroupBuilder api)
    {
        var deliveries = api.MapGroup("/admin/deliveries").WithTags("Admin: deliveries").RequireStaff(Permissions.DeliveriesRead);

        deliveries.MapGet("/", ListAsync).BranchAware().WithName("AdminListDeliveries");
        // The company's drivers, whatever their own scope: a delivery can be given to any of them.
        deliveries.MapGet("/drivers", ListDriversAsync).BranchAware().WithName("AdminListDeliveryDrivers");
        deliveries.MapGet("/reservations", ListReservationsAsync).BranchAware().WithName("AdminListDeliveryReservations");
        deliveries.MapPost("/", CreateAsync).RequirePermission(Permissions.DeliveriesManage).BranchAware().WithName("AdminCreateDelivery");
        deliveries.MapPut("/{id}/status", UpdateStatusAsync).RequirePermission(Permissions.DeliveriesManage).ScopedToDelivery("id").WithName("AdminUpdateDeliveryStatus");
        deliveries.MapPost("/{id}/location", AddLocationAsync).RequirePermission(Permissions.DeliveriesManage).ScopedToDelivery("id").WithName("AdminAddDeliveryLocation");
        deliveries.MapGet("/{id}/locations", ListLocationsAsync).ScopedToDelivery("id").WithName("AdminListDeliveryLocations");
        deliveries.MapGet("/{id}/location/latest", LatestLocationAsync).ScopedToDelivery("id").WithName("AdminLatestDeliveryLocation");

        return api;
    }

    private static async Task<IResult> ListAsync(
        string? status, string? page, string? limit, HttpContext context, RequestTenant tenant, IDeliveryRepository repository, CancellationToken cancellationToken)
    {
        var paging = Paging.FromRaw(page, limit, DefaultLimit);
        var result = await repository.ListAsync(
            tenant.Id, string.IsNullOrEmpty(status) ? null : status, context.Staff().BranchIds, paging, cancellationToken);
        return Results.Ok(new { deliveries = result.Deliveries, total = result.Total });
    }

    private static async Task<IResult> ListDriversAsync(RequestTenant tenant, IDeliveryRepository repository, CancellationToken cancellationToken) =>
        Results.Ok(new { drivers = await repository.ListDriversAsync(tenant.Id, cancellationToken) });

    private static async Task<IResult> ListReservationsAsync(HttpContext context, RequestTenant tenant, IDeliveryRepository repository, CancellationToken cancellationToken) =>
        Results.Ok(new { reservations = await repository.ListReservationsAsync(tenant.Id, context.Staff().BranchIds, cancellationToken) });

    private static async Task<IResult> CreateAsync(
        HttpContext context, RequestTenant tenant, IDeliveryRepository repository, IBranchScopeRepository scopes, CancellationToken cancellationToken)
    {
        var (body, bodyError) = await JsonBody.ReadObjectAsync(context.Request, cancellationToken);
        if (bodyError is not null)
        {
            return bodyError;
        }

        var (delivery, error) = DeliveryRequest.ReadNew(body);
        if (delivery is null)
        {
            return ErrorHandling.Error(StatusCodes.Status400BadRequest, error!);
        }

        // A booking outside a scoped member's branches is answered as one that does not exist (ADR 18).
        if (context.Staff().BranchIds is { } branchIds
            && !await scopes.ReservationInScopeAsync(tenant.Id, delivery.ReservationId, branchIds, cancellationToken))
        {
            return ErrorHandling.Error(StatusCodes.Status400BadRequest, "Reservation not found");
        }

        var result = await repository.CreateAsync(tenant.Id, delivery, cancellationToken);
        return result.Status switch
        {
            DeliveryWriteStatus.ReservationNotFound => ErrorHandling.Error(StatusCodes.Status400BadRequest, "Reservation not found"),
            DeliveryWriteStatus.DriverNotFound => ErrorHandling.Error(StatusCodes.Status400BadRequest, "Driver not found"),
            _ => Results.Json(new { delivery = result.Delivery }, statusCode: StatusCodes.Status201Created),
        };
    }

    private static async Task<IResult> UpdateStatusAsync(string id, HttpContext context, RequestTenant tenant, IDeliveryRepository repository, CancellationToken cancellationToken)
    {
        var (body, bodyError) = await JsonBody.ReadObjectAsync(context.Request, cancellationToken);
        if (bodyError is not null)
        {
            return bodyError;
        }

        // Express checks the status before it looks for the delivery.
        if (DeliveryRequest.ReadStatus(body) is not { } status)
        {
            return ErrorHandling.Error(StatusCodes.Status400BadRequest, DeliveryRequest.InvalidStatusMessage);
        }

        return await repository.UpdateStatusAsync(tenant.Id, id, status, cancellationToken) is { } delivery
            ? Results.Ok(new { delivery })
            : ErrorHandling.Error(StatusCodes.Status404NotFound, DeliveryNotFound);
    }

    private static async Task<IResult> AddLocationAsync(string id, HttpContext context, RequestTenant tenant, IDeliveryRepository repository, CancellationToken cancellationToken)
    {
        var (body, bodyError) = await JsonBody.ReadObjectAsync(context.Request, cancellationToken);
        if (bodyError is not null)
        {
            return bodyError;
        }

        var (location, error) = DeliveryRequest.ReadLocation(body);
        if (location is null)
        {
            return ErrorHandling.Error(StatusCodes.Status400BadRequest, error!);
        }

        return await repository.AddLocationAsync(tenant.Id, id, location, cancellationToken)
            ? Results.Ok(new { success = true })
            : ErrorHandling.Error(StatusCodes.Status404NotFound, DeliveryNotFound);
    }

    private static async Task<IResult> ListLocationsAsync(string id, RequestTenant tenant, IDeliveryRepository repository, CancellationToken cancellationToken) =>
        Results.Ok(new { locations = await repository.ListLocationsAsync(tenant.Id, id, LocationHistoryLimit, cancellationToken) });

    private static async Task<IResult> LatestLocationAsync(string id, RequestTenant tenant, IDeliveryRepository repository, CancellationToken cancellationToken)
    {
        var latest = await repository.ListLocationsAsync(tenant.Id, id, 1, cancellationToken);
        return Results.Ok(new { location = latest.Count > 0 ? latest[0] : null });
    }
}
