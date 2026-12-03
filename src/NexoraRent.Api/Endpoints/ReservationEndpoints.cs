using NexoraRent.Api.Auth;
using NexoraRent.Api.Http;
using NexoraRent.Core.Reservations;

namespace NexoraRent.Api.Endpoints;

/// <summary>
/// Customer reservations, ported from <c>server/src/routes/reservations.routes.js</c>.
/// The admin routes are in <see cref="AdminReservationEndpoints"/>; both take the same per-car lock.
/// </summary>
internal static class ReservationEndpoints
{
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

    private static async Task<IResult> CreateAsync(HttpContext context, RequestTenant tenant, IReservationRepository repository, CancellationToken cancellationToken)
    {
        var (body, bodyError) = await JsonBody.ReadObjectAsync(context.Request, cancellationToken);
        if (bodyError is not null)
        {
            return bodyError;
        }

        var customer = context.CurrentUser() is { IsCustomer: true } signedIn ? signedIn : null;
        var (request, issues) = ReservationRequest.Read(body, isGuest: customer is null);
        if (request is null)
        {
            return ErrorHandling.ValidationFailed(issues);
        }

        try
        {
            var reservation = await repository.CreateAsync(tenant.Id, request with { BrandId = tenant.BrandId }, customer?.Id, cancellationToken);
            return Results.Json(new { reservation }, statusCode: StatusCodes.Status201Created);
        }
        catch (ReservationException exception)
        {
            return ErrorHandling.Error(StatusCode(exception.Failure), exception.Message);
        }
    }

    internal static int StatusCode(ReservationFailure failure) => failure switch
    {
        ReservationFailure.NotFound => StatusCodes.Status404NotFound,
        ReservationFailure.Conflict => StatusCodes.Status409Conflict,
        ReservationFailure.Busy => StatusCodes.Status503ServiceUnavailable,
        _ => StatusCodes.Status400BadRequest,
    };
}
