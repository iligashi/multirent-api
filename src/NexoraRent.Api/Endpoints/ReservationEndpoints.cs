using NexoraRent.Api.Auth;
using NexoraRent.Api.Http;
using NexoraRent.Core.Billing;
using NexoraRent.Core.Reservations;

namespace NexoraRent.Api.Endpoints;

/// <summary>
/// Customer reservations, ported from <c>server/src/routes/reservations.routes.js</c>.
/// The admin routes are in <see cref="AdminReservationEndpoints"/>; both take the same per-car lock.
/// </summary>
internal static class ReservationEndpoints
{
    private const string BookingsPaused = "This company is not taking online bookings right now";

    public static RouteGroupBuilder MapReservationEndpoints(this RouteGroupBuilder api)
    {
        var reservations = api.MapGroup("/reservations")
            .WithTags("Reservations")
            .RequireStorefront()
            .RequireRateLimiting(RateLimiting.ReservationsPolicy);

        // Guests can book too: a customer's token makes it the customer's booking, anything else
        // (no token, a staff token) is a guest booking with the guest's details.
        reservations.MapPost("/", CreateAsync).WithName("CreateReservation");

        // A customer's own bookings. Staff identities do not book; they use the admin routes.
        reservations.MapGet("/mine", async (HttpContext context, RequestTenant tenant, IReservationRepository repository, CancellationToken cancellationToken) =>
                Results.Ok(new { reservations = await repository.ListForCustomerAsync(tenant.Id, context.CurrentUser()!.Id, cancellationToken) }))
            .RequireCustomer()
            .WithName("ListMyReservations");

        reservations.MapGet("/{id}", async (string id, HttpContext context, RequestTenant tenant, IReservationRepository repository, CancellationToken cancellationToken) =>
            {
                var reservation = await repository.GetForCustomerAsync(tenant.Id, id, context.CurrentUser()!.Id, cancellationToken);
                return reservation is null
                    ? ErrorHandling.Error(StatusCodes.Status404NotFound, "Reservation not found")
                    : Results.Ok(new { reservation });
            })
            .RequireCustomer()
            .WithName("GetReservation");

        reservations.MapPut("/{id}/cancel", async (string id, HttpContext context, RequestTenant tenant, IReservationRepository repository, CancellationToken cancellationToken) =>
            {
                var reservation = await repository.CancelAsync(tenant.Id, id, context.CurrentUser()!.Id, cancellationToken);
                return reservation is null
                    ? ErrorHandling.Error(StatusCodes.Status404NotFound, "Reservation not found or cannot be cancelled")
                    : Results.Ok(new { reservation });
            })
            .RequireCustomer()
            .WithName("CancelReservation");

        return api;
    }

    private static async Task<IResult> CreateAsync(
        HttpContext context, RequestTenant tenant, IReservationRepository repository, IBillingRepository billing, BillingSettings billingSettings,
        TimeProvider time, CancellationToken cancellationToken)
    {
        // A company long overdue on its MultiRent bill takes no new online bookings (ADR 21);
        // its staff can still book in the admin, and confirmed rentals run as booked.
        if ((await billingSettings.StandingAsync(billing, tenant.Id, time.GetUtcNow().UtcDateTime, cancellationToken)).BookingsPaused)
        {
            return ErrorHandling.Error(StatusCodes.Status403Forbidden, BookingsPaused, "bookings_paused");
        }

        var (body, bodyError) = await JsonBody.ReadObjectAsync(context.Request, cancellationToken);
        if (bodyError is not null)
        {
            return bodyError;
        }

        var (key, keyError) = ReadIdempotencyKey(context.Request);
        if (keyError is not null)
        {
            return keyError;
        }

        var customer = context.CurrentUser() is { IsCustomer: true } signedIn ? signedIn : null;
        var (request, issues) = ReservationRequest.Read(body, isGuest: customer is null);
        if (request is null)
        {
            return ErrorHandling.ValidationFailed(issues);
        }

        var booking = request with { BrandId = tenant.BrandId };
        var sender = customer is null ? "guest" : $"customer:{customer.Id}";
        try
        {
            var result = await repository.CreateAsync(tenant.Id, booking, customer?.Id, IdempotencyKeys.For(key, sender, booking), cancellationToken);
            MarkReplay(context, result);
            return Results.Json(new { reservation = result.Reservation }, statusCode: StatusCodes.Status201Created);
        }
        catch (ReservationException exception)
        {
            return Failure(exception);
        }
    }

    /// <summary>The optional <c>Idempotency-Key</c> header (ADR 13), or a 400 when it is malformed.</summary>
    internal static (string? Key, IResult? Error) ReadIdempotencyKey(HttpRequest request)
    {
        if (!request.Headers.TryGetValue(IdempotencyKeys.Header, out var values))
        {
            return (null, null);
        }

        var key = values.Count == 1 ? values[0] : null;
        return IdempotencyKeys.IsValid(key)
            ? (key, null)
            : (null, ErrorHandling.Error(StatusCodes.Status400BadRequest, IdempotencyKeys.InvalidMessage));
    }

    /// <summary>Tells the client a retried request returned the booking it had already made.</summary>
    internal static void MarkReplay(HttpContext context, BookingResult result)
    {
        if (result.Replayed)
        {
            context.Response.Headers[IdempotencyKeys.ReplayedHeader] = "true";
        }
    }

    internal static IResult Failure(ReservationException exception) => exception.Failure == ReservationFailure.IdempotencyKeyReused
        ? ErrorHandling.Error(StatusCodes.Status422UnprocessableEntity, exception.Message, IdempotencyKeys.ReusedCode)
        : ErrorHandling.Error(StatusCode(exception.Failure), exception.Message);

    internal static int StatusCode(ReservationFailure failure) => failure switch
    {
        ReservationFailure.NotFound => StatusCodes.Status404NotFound,
        ReservationFailure.Conflict => StatusCodes.Status409Conflict,
        ReservationFailure.Busy => StatusCodes.Status503ServiceUnavailable,
        ReservationFailure.IdempotencyKeyReused => StatusCodes.Status422UnprocessableEntity,
        _ => StatusCodes.Status400BadRequest,
    };
}
