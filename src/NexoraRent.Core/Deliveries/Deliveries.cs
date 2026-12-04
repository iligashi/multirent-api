using System.Text.Json;

namespace NexoraRent.Core.Deliveries;

/// <summary>A row of <c>delivery_assignments</c> (<c>da.*</c>) with its driver's name.</summary>
public record DeliveryAssignment
{
    public required string Id { get; init; }
    public required string ReservationId { get; init; }
    public required string DriverId { get; init; }
    public required string Type { get; init; }
    public string? Status { get; init; }
    public decimal? PickupLat { get; init; }
    public decimal? PickupLng { get; init; }
    public decimal? DestinationLat { get; init; }
    public decimal? DestinationLng { get; init; }
    public string? DestinationAddress { get; init; }
    public DateTime? StartedAt { get; init; }
    public DateTime? CompletedAt { get; init; }
    public DateTime? EstimatedArrival { get; init; }
    public string? Notes { get; init; }
    public DateTime? CreatedAt { get; init; }
    public string? DriverName { get; init; }
}

/// <summary>A delivery after a status change: the driver's phone is added.</summary>
public record DeliveryWithDriverPhone : DeliveryAssignment
{
    public string? DriverPhone { get; init; }
}

/// <summary>A delivery in the list, with its reservation, customer and car.</summary>
public sealed record DeliveryListItem : DeliveryWithDriverPhone
{
    public string? ReservationNo { get; init; }
    public string? CustomerName { get; init; }
    public string? CustomerPhone { get; init; }
    public string? CarName { get; init; }
}

public sealed record DeliveryPage(IReadOnlyList<DeliveryListItem> Deliveries, int Total);

/// <summary>A user who can be given a delivery.</summary>
public sealed record DeliveryDriver
{
    public required string Id { get; init; }
    public string? FirstName { get; init; }
    public string? LastName { get; init; }
    public string? Phone { get; init; }
}

/// <summary>A confirmed or active reservation offered when assigning a delivery.</summary>
public sealed record DeliveryReservationOption
{
    public required string Id { get; init; }
    public string? ReservationNo { get; init; }
    public string? CustomerName { get; init; }
    public string? CarName { get; init; }
    public DateTime? PickupDate { get; init; }
    public DateTime? ReturnDate { get; init; }
}

/// <summary>A row of <c>driver_locations</c> as the location endpoints show it.</summary>
public sealed record DriverLocation
{
    public decimal Lat { get; init; }
    public decimal Lng { get; init; }
    public decimal? Speed { get; init; }
    public decimal? Heading { get; init; }
    public DateTime? RecordedAt { get; init; }
}

public sealed record NewDelivery(
    string ReservationId, string DriverId, string Type, decimal? DestinationLat, decimal? DestinationLng, string? DestinationAddress, string? Notes);

public sealed record NewDriverLocation(decimal Lat, decimal Lng, decimal? Speed, decimal? Heading);

public enum DeliveryWriteStatus
{
    Saved,
    ReservationNotFound,
    DriverNotFound,
}

public sealed record DeliveryWrite(DeliveryWriteStatus Status, DeliveryAssignment? Delivery = null);

/// <summary>The values of the <c>delivery_assignments</c> enums.</summary>
public static class DeliveryValues
{
    public const string EnRoute = "en_route";
    public const string Completed = "completed";

    public static readonly IReadOnlyList<string> Types = ["delivery", "return_pickup"];

    public static readonly IReadOnlyList<string> Statuses = ["assigned", EnRoute, "arrived", Completed, "cancelled"];
}

/// <summary>Reads the bodies of the <c>/admin/deliveries</c> writes.</summary>
public static class DeliveryRequest
{
    public const string RequiredMessage = "reservation_id, driver_id, type required";
    public const string InvalidStatusMessage = "Invalid status";
    public const string LocationRequiredMessage = "lat and lng required";

    private const int MaxIdLength = 36;
    private const int MaxTextLength = BodyReader.TextColumnBytes;

    // DECIMAL(6,2) and DECIMAL(5,2) hold up to 9999.99 and 999.99; a heading is a compass bearing.
    private const decimal MaxSpeed = 9_999.99m;
    private const decimal MaxHeading = 360m;

    public static (NewDelivery? Delivery, string? Error) ReadNew(JsonElement body)
    {
        var reader = new BodyReader(body);
        if (!reader.IsTruthy("reservation_id") || !reader.IsTruthy("driver_id") || !reader.IsTruthy("type"))
        {
            return (null, RequiredMessage);
        }

        var reservationId = reader.RequiredText("reservation_id", MaxIdLength);
        var driverId = reader.RequiredText("driver_id", MaxIdLength);
        var type = reader.OneOf("type", DeliveryValues.Types);
        var lat = reader.OptionalDecimalInRange("destination_lat", -90m, 90m, 7);
        var lng = reader.OptionalDecimalInRange("destination_lng", -180m, 180m, 7);
        var address = reader.OptionalText("destination_address", MaxTextLength);
        var notes = reader.OptionalText("notes", MaxTextLength);

        return reader.Error is null
            ? (new NewDelivery(reservationId!, driverId!, type!, lat, lng, address, notes), null)
            : (null, reader.Error);
    }

    /// <summary>The status of <c>PUT /:id/status</c>, or null when it is not one of the statuses.</summary>
    public static string? ReadStatus(JsonElement body) =>
        body.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String && DeliveryValues.Statuses.Contains(status.GetString()!)
            ? status.GetString()
            : null;

    public static (NewDriverLocation? Location, string? Error) ReadLocation(JsonElement body)
    {
        var reader = new BodyReader(body);
        if (!reader.IsTruthy("lat") || !reader.IsTruthy("lng"))
        {
            return (null, LocationRequiredMessage);
        }

        var lat = reader.DecimalInRange("lat", -90m, 90m, 7);
        var lng = reader.DecimalInRange("lng", -180m, 180m, 7);
        var speed = reader.OptionalDecimalInRange("speed", 0m, MaxSpeed, 2);
        var heading = reader.OptionalDecimalInRange("heading", 0m, MaxHeading, 2);

        return reader.Error is null ? (new NewDriverLocation(lat, lng, speed, heading), null) : (null, reader.Error);
    }
}

/// <summary>Mirrors <c>server/src/routes/admin.delivery.routes.js</c>.</summary>
public interface IDeliveryRepository
{
    /// <param name="status">Null lists every status.</param>
    /// <param name="branchIds">A scoped member's branches (ADR 18): only deliveries for bookings picked up or returned there; null for all.</param>
    Task<DeliveryPage> ListAsync(string tenantId, string? status, IReadOnlyList<string>? branchIds, Paging paging, CancellationToken cancellationToken);

    Task<IReadOnlyList<DeliveryDriver>> ListDriversAsync(string tenantId, CancellationToken cancellationToken);

    /// <param name="branchIds">As for <see cref="ListAsync"/>.</param>
    Task<IReadOnlyList<DeliveryReservationOption>> ListReservationsAsync(string tenantId, IReadOnlyList<string>? branchIds, CancellationToken cancellationToken);

    /// <summary>Assigns a delivery; the driver must hold one of <see cref="Tenancy.TenantRoles.Drivers"/> in an active membership of the tenant.</summary>
    Task<DeliveryWrite> CreateAsync(string tenantId, NewDelivery delivery, CancellationToken cancellationToken);

    /// <summary>Sets the status, stamping <c>started_at</c> or <c>completed_at</c>; null when there is no such delivery.</summary>
    Task<DeliveryWithDriverPhone?> UpdateStatusAsync(string tenantId, string id, string status, CancellationToken cancellationToken);

    /// <summary>Records a position for the delivery's driver; false when there is no such delivery.</summary>
    Task<bool> AddLocationAsync(string tenantId, string id, NewDriverLocation location, CancellationToken cancellationToken);

    /// <summary>The latest <paramref name="limit"/> positions, newest first.</summary>
    Task<IReadOnlyList<DriverLocation>> ListLocationsAsync(string tenantId, string id, int limit, CancellationToken cancellationToken);
}
