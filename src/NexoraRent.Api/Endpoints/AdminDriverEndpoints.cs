using NexoraRent.Api.Auth;
using NexoraRent.Api.Http;
using NexoraRent.Core;
using NexoraRent.Core.Drivers;
using NexoraRent.Core.Tenancy;

namespace NexoraRent.Api.Endpoints;

/// <summary>
/// The drivers of a rental and their documents (ADR 12). Seeing them needs
/// customers.documents.read and changing them customers.documents.manage; every request,
/// reads included, is written to <c>admin_audit_log</c>.
/// </summary>
internal static class AdminDriverEndpoints
{
    private const string ReservationNotFound = "Reservation not found";
    private const string DriverNotFound = "Driver not found";

    public static RouteGroupBuilder MapAdminDriverEndpoints(this RouteGroupBuilder api)
    {
        var drivers = api.MapGroup("/admin/reservations/{reservationId}/drivers")
            .WithTags("Admin: drivers")
            .RequireStaff(Permissions.CustomerDocumentsRead)
            .ScopedToReservation("reservationId")
            .AuditReads();

        drivers.MapGet("/", ListAsync).WithName("AdminListRentalDrivers");
        drivers.MapPost("/", AddAsync).RequirePermission(Permissions.CustomerDocumentsManage).WithName("AdminAddRentalDriver");
        drivers.MapPut("/{driverId}", UpdateAsync).RequirePermission(Permissions.CustomerDocumentsManage).WithName("AdminUpdateRentalDriver");
        drivers.MapDelete("/{driverId}", RemoveAsync).RequirePermission(Permissions.CustomerDocumentsManage).WithName("AdminRemoveRentalDriver");
        drivers.MapPut("/{driverId}/retention-hold", HoldAsync).RequirePermission(Permissions.CustomerDocumentsManage).WithName("AdminHoldRentalDriver");

        return api;
    }

    private static async Task<IResult> ListAsync(string reservationId, RequestTenant tenant, IRentalDriverRepository repository, CancellationToken cancellationToken) =>
        await repository.ListAsync(tenant.Id, reservationId, cancellationToken) is { } drivers
            ? Results.Ok(new
            {
                reservation_id = drivers.ReservationId,
                reservation_status = drivers.ReservationStatus,
                ready_for_pickup = drivers.ReadyForPickup,
                pickup_problems = drivers.PickupProblems,
                drivers = drivers.Drivers,
            })
            : ErrorHandling.Error(StatusCodes.Status404NotFound, ReservationNotFound);

    private static async Task<IResult> AddAsync(
        string reservationId, HttpContext context, RequestTenant tenant, IRentalDriverRepository repository, CancellationToken cancellationToken)
    {
        var (driver, error) = await ReadAsync(context, cancellationToken);
        return driver is null
            ? error!
            : WriteResult(await repository.AddAsync(tenant.Id, reservationId, driver, context.CurrentUser()!.Id, cancellationToken), context, StatusCodes.Status201Created);
    }

    private static async Task<IResult> UpdateAsync(
        string reservationId, string driverId, HttpContext context, RequestTenant tenant, IRentalDriverRepository repository, CancellationToken cancellationToken)
    {
        var (driver, error) = await ReadAsync(context, cancellationToken);
        return driver is null
            ? error!
            : WriteResult(await repository.UpdateAsync(tenant.Id, reservationId, driverId, driver, context.CurrentUser()!.Id, cancellationToken), context, StatusCodes.Status200OK);
    }

    private static async Task<IResult> RemoveAsync(
        string reservationId, string driverId, RequestTenant tenant, IRentalDriverRepository repository,
        IDocumentScanRepository scans, IDocumentStorage storage, CancellationToken cancellationToken)
    {
        // The driver's scans go first (ADR 15): a scan row must not outlive its driver, nor an object its row.
        await DocumentScanRemoval.RemoveAsync(
            await scans.ListObjectsAsync(tenant.Id, reservationId, driverId, cancellationToken), scans, storage, cancellationToken);

        return await repository.RemoveAsync(tenant.Id, reservationId, driverId, cancellationToken) switch
        {
            DriverWriteStatus.ReservationNotFound => ErrorHandling.Error(StatusCodes.Status404NotFound, ReservationNotFound),
            DriverWriteStatus.DriverNotFound => ErrorHandling.Error(StatusCodes.Status404NotFound, DriverNotFound),
            _ => Results.Ok(new { removed = driverId }),
        };
    }

    private static async Task<IResult> HoldAsync(
        string reservationId, string driverId, HttpContext context, RequestTenant tenant, IRentalDriverRepository repository, CancellationToken cancellationToken)
    {
        var (body, bodyError) = await JsonBody.ReadObjectAsync(context.Request, cancellationToken);
        if (bodyError is not null)
        {
            return bodyError;
        }

        var reader = new BodyReader(body);
        var hold = reader.Flag("retention_hold");
        return reader.Error is not null
            ? ErrorHandling.Error(StatusCodes.Status400BadRequest, reader.Error)
            : WriteResult(await repository.SetRetentionHoldAsync(tenant.Id, reservationId, driverId, hold, cancellationToken), context, StatusCodes.Status200OK);
    }

    private static async Task<(DriverDocuments? Driver, IResult? Error)> ReadAsync(HttpContext context, CancellationToken cancellationToken)
    {
        var (body, bodyError) = await JsonBody.ReadObjectAsync(context.Request, cancellationToken);
        if (bodyError is not null)
        {
            return (null, bodyError);
        }

        var (driver, error) = DriverDocumentsRequest.Read(body);
        return driver is null ? (null, ErrorHandling.Error(StatusCodes.Status400BadRequest, error!)) : (driver, null);
    }

    private static IResult WriteResult(DriverWrite result, HttpContext context, int successStatus)
    {
        switch (result.Status)
        {
            case DriverWriteStatus.ReservationNotFound:
                return ErrorHandling.Error(StatusCodes.Status404NotFound, ReservationNotFound);
            case DriverWriteStatus.DriverNotFound:
                return ErrorHandling.Error(StatusCodes.Status404NotFound, DriverNotFound);
            case DriverWriteStatus.PrimaryExists:
                return ErrorHandling.Error(StatusCodes.Status409Conflict, "The rental already has a primary driver", "primary_driver_exists");
            case DriverWriteStatus.Purged:
                return ErrorHandling.Error(StatusCodes.Status409Conflict, "This driver's documents were removed; record the driver again", "documents_removed");
        }

        // The audit row names the outcome, never the document numbers themselves.
        var driver = result.Driver!;
        context.Items[AdminAuditMiddleware.ChangeSummaryItem] = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["driver_id"] = driver.Id,
            ["is_primary"] = driver.IsPrimary,
            ["check_result"] = driver.CheckResult,
            ["check_failures"] = driver.CheckFailures,
            ["retention_hold"] = driver.RetentionHold,
        };
        return Results.Json(new { driver }, statusCode: successStatus);
    }
}
