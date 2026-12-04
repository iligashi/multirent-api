using NexoraRent.Api.Auth;
using NexoraRent.Api.Http;
using NexoraRent.Core;
using NexoraRent.Core.Documents;
using NexoraRent.Core.Notifications;
using NexoraRent.Core.Reservations;
using NexoraRent.Core.Tenancy;

namespace NexoraRent.Api.Endpoints;

/// <summary>
/// The reservation routes of <c>server/src/routes/admin.routes.js</c>, open to staff, managers and
/// owners as in Express.
/// </summary>
internal static partial class AdminReservationEndpoints
{
    private const int DefaultLimit = 20;

    public static RouteGroupBuilder MapAdminReservationEndpoints(this RouteGroupBuilder api)
    {
        var reservations = api.MapGroup("/admin/reservations").WithTags("Admin: reservations").RequireStaff(Permissions.ReservationsRead);

        // Branch-aware (ADR 18): lists show a scoped member their branches' bookings, and the routes
        // about one booking answer only for those.
        reservations.MapGet("/", ListAsync).BranchAware().WithName("AdminListReservations");
        reservations.MapGet("/calendar", async (HttpContext context, RequestTenant tenant, IAdminReservationRepository repository, CancellationToken cancellationToken) =>
                Results.Ok(new { calendar = await repository.CalendarAsync(tenant.Id, context.Staff().BranchIds, cancellationToken) }))
            .BranchAware()
            .WithName("AdminReservationCalendar");
        reservations.MapPost("/", CreateAsync).RequirePermission(Permissions.ReservationsManage).BranchAware().WithName("AdminCreateReservation");
        reservations.MapPut("/{id}/status", UpdateStatusAsync).RequirePermission(Permissions.ReservationsManage).ScopedToReservation("id").WithName("AdminUpdateReservationStatus");
        // Bulk (each booking as by PUT /{id}/status): a scoped member's bookings elsewhere are "Reservation not found".
        reservations.MapPost("/bulk/status", BulkStatusAsync).RequirePermission(Permissions.ReservationsManage).BranchAware().WithName("AdminBulkReservationStatus");
        reservations.MapPut("/{id}/extend", ExtendAsync).RequirePermission(Permissions.ReservationsManage).ScopedToReservation("id").WithName("AdminExtendReservation");
        reservations.MapGet("/{id}/invoice", InvoiceAsync).ScopedToReservation("id").WithName("AdminReservationInvoice");

        return api;
    }

    private static async Task<IResult> ListAsync(
        string? status, string? car_id, string? search, string? page, string? limit, HttpContext context, RequestTenant tenant, IAdminReservationRepository repository, CancellationToken cancellationToken)
    {
        // Express skips empty filters and the status "all".
        var filter = new AdminReservationFilter(
            string.IsNullOrEmpty(status) || status == "all" ? null : status,
            string.IsNullOrEmpty(car_id) ? null : car_id,
            string.IsNullOrEmpty(search) ? null : search,
            context.Staff().BranchIds);
        var paging = Paging.FromRaw(page, limit, DefaultLimit);
        var result = await repository.ListAsync(tenant.Id, filter, paging, cancellationToken);
        return Results.Ok(new { reservations = result.Reservations, total = result.Total, page = paging.Page });
    }

    private static async Task<IResult> CreateAsync(
        HttpContext context, RequestTenant tenant, IReservationRepository reservations, IAdminReservationRepository repository, CancellationToken cancellationToken)
    {
        var (body, bodyError) = await JsonBody.ReadObjectAsync(context.Request, cancellationToken);
        if (bodyError is not null)
        {
            return bodyError;
        }

        var (key, keyError) = ReservationEndpoints.ReadIdempotencyKey(context.Request);
        if (keyError is not null)
        {
            return keyError;
        }

        var (request, issues) = ReservationRequest.ReadAdmin(body);
        if (request is null)
        {
            return ErrorHandling.ValidationFailed(issues);
        }

        // A scoped member books only at their branches (ADR 18).
        if (!BranchScopes.Covers(context.Staff().BranchIds, request.PickupLocation, request.DropoffLocation))
        {
            return ErrorHandling.Error(StatusCodes.Status403Forbidden, "The pickup or the return branch must be one of yours");
        }

        try
        {
            // Staff book for a customer as a guest booking: the customer's details, no account.
            var sender = $"staff:{context.CurrentUser()!.Id}";
            var created = await reservations.CreateAsync(
                tenant.Id, request, customerAccountId: null, IdempotencyKeys.For(key, sender, request), cancellationToken);
            ReservationEndpoints.MarkReplay(context, created);
            var reservation = await repository.GetCreatedAsync(tenant.Id, created.Reservation.Id, cancellationToken);
            return Results.Json(new { reservation }, statusCode: StatusCodes.Status201Created);
        }
        catch (ReservationException exception)
        {
            return ReservationEndpoints.Failure(exception);
        }
    }

    private static async Task<IResult> UpdateStatusAsync(
        string id,
        HttpContext context,
        RequestTenant tenant,
        IAdminReservationRepository repository,
        INotificationSender notifications,
        ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        var (body, bodyError) = await JsonBody.ReadObjectAsync(context.Request, cancellationToken);
        if (bodyError is not null)
        {
            return bodyError;
        }

        // Express checks the status before it looks for the reservation.
        if (AdminReservationRequest.ReadStatus(body) is not { } status)
        {
            return ErrorHandling.Error(StatusCodes.Status400BadRequest, AdminReservationRequest.InvalidStatusMessage);
        }

        var (adminNotes, notesError) = AdminReservationRequest.ReadAdminNotes(body);
        if (notesError is not null)
        {
            return ErrorHandling.Error(StatusCodes.Status400BadRequest, notesError);
        }

        StatusChange change;
        try
        {
            change = await repository.UpdateStatusAsync(tenant.Id, id, status, adminNotes, cancellationToken);
        }
        catch (ReservationException exception)
        {
            return ErrorHandling.Error(ReservationEndpoints.StatusCode(exception.Failure), exception.Message);
        }

        context.Items[AdminAuditMiddleware.ChangeSummaryItem] = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["status"] = new { from = change.From, to = change.To },
        };

        var reservation = change.Reservation;
        if (!string.IsNullOrEmpty(reservation.CustomerPhone))
        {
            await NotifyAsync(notifications, loggers.CreateLogger(typeof(AdminReservationEndpoints)), tenant.Id, reservation, status, cancellationToken);
        }

        return Results.Ok(new { reservation });
    }

    private static async Task<IResult> BulkStatusAsync(
        HttpContext context,
        RequestTenant tenant,
        IAdminReservationRepository repository,
        IBranchScopeRepository scopes,
        INotificationSender notifications,
        ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        var (body, ids, error) = await BulkActions.ReadAsync(context.Request, cancellationToken);
        if (error is not null)
        {
            return error;
        }

        if (AdminReservationRequest.ReadStatus(body) is not { } status)
        {
            return ErrorHandling.Error(StatusCodes.Status400BadRequest, AdminReservationRequest.InvalidStatusMessage);
        }

        var (adminNotes, notesError) = AdminReservationRequest.ReadAdminNotes(body);
        if (notesError is not null)
        {
            return ErrorHandling.Error(StatusCodes.Status400BadRequest, notesError);
        }

        var branchIds = context.Staff().BranchIds;
        var logger = loggers.CreateLogger(typeof(AdminReservationEndpoints));
        return await BulkActions.RunAsync(context, ids, new { status }, async (id, token) =>
        {
            if (branchIds is not null && !await scopes.ReservationInScopeAsync(tenant.Id, id, branchIds, token))
            {
                return "Reservation not found";
            }

            StatusChange change;
            try
            {
                change = await repository.UpdateStatusAsync(tenant.Id, id, status, adminNotes, token);
            }
            catch (ReservationException exception)
            {
                return exception.Message;
            }

            if (!string.IsNullOrEmpty(change.Reservation.CustomerPhone))
            {
                await NotifyAsync(notifications, logger, tenant.Id, change.Reservation, status, token);
            }

            return null;
        });
    }

    /// <summary>Logs the WhatsApp message for the change. As in Express, a failure here does not fail the change.</summary>
    private static async Task NotifyAsync(
        INotificationSender notifications, ILogger logger, string tenantId, ReservationWithCustomer reservation, string status, CancellationToken cancellationToken)
    {
        try
        {
            if (status == "confirmed")
            {
                await notifications.SendAsync(tenantId, "booking_confirmation", reservation.CustomerPhone!, reservation.Id, reservation.UserId, null, cancellationToken);
            }
            else
            {
                await notifications.SendAsync(
                    tenantId, "status_change", reservation.CustomerPhone!, reservation.Id, reservation.UserId,
                    new Dictionary<string, string?>(StringComparer.Ordinal) { ["status"] = status }, cancellationToken);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogNotificationFailed(logger, exception, reservation.Id, status);
        }
    }

    private static async Task<IResult> ExtendAsync(string id, HttpContext context, RequestTenant tenant, IAdminReservationRepository repository, CancellationToken cancellationToken)
    {
        var (body, bodyError) = await JsonBody.ReadObjectAsync(context.Request, cancellationToken);
        if (bodyError is not null)
        {
            return bodyError;
        }

        if (AdminReservationRequest.ReadExtraDays(body) is not { } days)
        {
            return ErrorHandling.Error(StatusCodes.Status400BadRequest, AdminReservationRequest.InvalidDaysMessage);
        }

        try
        {
            var (reservation, changes) = await repository.ExtendAsync(tenant.Id, id, days, cancellationToken);
            context.Items[AdminAuditMiddleware.ChangeSummaryItem] = changes;
            return Results.Ok(new { reservation });
        }
        catch (ReservationException exception)
        {
            return ErrorHandling.Error(ReservationEndpoints.StatusCode(exception.Failure), exception.Message);
        }
    }

    private static async Task<IResult> InvoiceAsync(string id, HttpContext context, RequestTenant tenant, IAdminReservationRepository repository, CancellationToken cancellationToken)
    {
        if (await repository.GetInvoiceAsync(tenant.Id, id, cancellationToken) is not { } invoice)
        {
            return ErrorHandling.Error(StatusCodes.Status404NotFound, "Reservation not found");
        }

        // Shown in the browser, as Express sends it.
        context.Response.Headers.ContentDisposition = $"inline; filename={InvoicePdf.FileName(invoice.ReservationNo)}";
        return Results.Bytes(InvoicePdf.Render(invoice), "application/pdf");
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Status notification failed for reservation {ReservationId} ({Status})")]
    private static partial void LogNotificationFailed(ILogger logger, Exception exception, string reservationId, string status);
}
