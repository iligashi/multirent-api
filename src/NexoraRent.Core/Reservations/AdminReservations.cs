using System.Globalization;
using System.Text.Json;
using NexoraRent.Core.Documents;
using NexoraRent.Core.Validation;

namespace NexoraRent.Core.Reservations;

/// <summary>A reservation with its car and the customer's details, guest or account (<c>admin.routes.js</c>).</summary>
public sealed record AdminReservation : Reservation
{
    public required string Brand { get; init; }
    public required string Model { get; init; }
    public string? CustomerName { get; init; }
    public string? CustomerPhone { get; init; }
    public string? CustomerEmail { get; init; }
}

/// <summary>The body of <c>PUT /admin/reservations/:id/status</c>: the reservation and the customer's name and phone.</summary>
public sealed record ReservationWithCustomer : Reservation
{
    public string? CustomerPhone { get; init; }
    public string? CustomerName { get; init; }
}

/// <summary>A booking made by staff, with its car and location names.</summary>
public sealed record AdminCreatedReservation : Reservation
{
    public required string Brand { get; init; }
    public required string Model { get; init; }
    public string? PickupLocationName { get; init; }
    public string? DropoffLocationName { get; init; }
}

public sealed record AdminReservationPage(IReadOnlyList<AdminReservation> Reservations, int Total);

/// <summary>The filters of <c>GET /admin/reservations</c>; null means no filter.</summary>
/// <summary>The list's filters; <paramref name="BranchIds"/> is a scoped member's branches (ADR 18), null for the whole company.</summary>
public sealed record AdminReservationFilter(string? Status, string? CarId, string? Search, IReadOnlyList<string>? BranchIds = null);

/// <summary>One car's row of <c>GET /admin/reservations/calendar</c>.</summary>
public sealed record CarCalendar(string CarId, string CarName, IReadOnlyList<CalendarBooking> Reservations);

/// <summary>A booking on the calendar: anything but cancelled, rejected or expired.</summary>
public sealed record CalendarBooking
{
    public required string Id { get; init; }
    public DateTime Start { get; init; }
    public DateTime End { get; init; }
    public required string Status { get; init; }
    public string? Customer { get; init; }
}

/// <summary>What a status change did, for the audit log and the follow-up work.</summary>
public sealed record StatusChange(string From, string To, ReservationWithCustomer Reservation);

/// <summary>What an extension changed, as Express records it in the audit log.</summary>
public sealed record ReservationExtension(
    DateTime NewDropoff,
    int NewTotalDays,
    IReadOnlyList<decimal> NewExtraLinePrices,
    decimal NewExtrasTotal,
    decimal NewTotalPrice);

/// <summary>The figures of a reservation that an extension reprices.</summary>
public sealed record ExtensionInput(
    DateTime Pickup,
    DateTime Dropoff,
    int TotalDays,
    decimal DailyRate,
    decimal? Discount,
    decimal? ExtrasTotal,
    IReadOnlyList<decimal> ExtraLinePrices);

/// <summary>The arithmetic of <c>extendReservation</c>, in whole cents like Express.</summary>
public static class ReservationExtensions
{
    /// <summary>
    /// Moves the dropoff <paramref name="extraDays"/> later and reprices the booking: started days
    /// count as full days, each extra line (or, with no lines, the extras total) scales with the
    /// days rounded half up, and the discount comes off the gross, never below zero.
    /// </summary>
    public static ReservationExtension Extend(ExtensionInput reservation, int extraDays)
    {
        ArgumentNullException.ThrowIfNull(reservation);
        var newDropoff = reservation.Dropoff.AddDays(extraDays);
        var newDays = (int)Math.Max(1, ((newDropoff - reservation.Pickup).Ticks + TimeSpan.TicksPerDay - 1) / TimeSpan.TicksPerDay);
        // Express divides by the stored day count; a row with none would fail there, so count it as one day.
        var oldDays = Math.Max(1, reservation.TotalDays);

        var linePrices = reservation.ExtraLinePrices.Select(price => Scale(Cents(price), newDays, oldDays)).ToList();
        var extrasCents = linePrices.Sum();
        if (linePrices.Count == 0 && Cents(reservation.ExtrasTotal ?? 0) > 0)
        {
            extrasCents = Scale(Cents(reservation.ExtrasTotal!.Value), newDays, oldDays);
        }

        var grossCents = (Cents(reservation.DailyRate) * newDays) + extrasCents;
        var discountCents = Cents(reservation.Discount ?? 0);
        var totalCents = grossCents > discountCents ? grossCents - discountCents : 0;

        return new ReservationExtension(
            newDropoff,
            newDays,
            [.. linePrices.Select(Money)],
            Money(extrasCents),
            Money(totalCents));
    }

    // DECIMAL(10,2) columns hold whole cents.
    private static long Cents(decimal value) => (long)decimal.Round(value * 100, MidpointRounding.AwayFromZero);

    private static long Scale(long cents, int newDays, int oldDays) => ((cents * newDays) + (oldDays / 2)) / oldDays;

    private static decimal Money(long cents) => cents / 100m;
}

/// <summary>The bodies of the admin status and extension routes, read as loosely as Express reads them.</summary>
public static class AdminReservationRequest
{
    public const string InvalidStatusMessage = "Invalid status";
    public const string InvalidDaysMessage = "Please provide a valid number of days (1-365)";

    /// <summary>Statuses staff may set. <c>expired</c> is set only by the hold job (ADR 13); staff confirm or reject it.</summary>
    public static readonly IReadOnlyList<string> Statuses = ["pending", "confirmed", "active", "completed", "cancelled", "rejected"];

    /// <summary>Statuses that hold the car, so a change to one checks for overlapping bookings.</summary>
    public static readonly IReadOnlyList<string> OccupyingStatuses = ["pending", "confirmed", "active"];

    /// <summary>Statuses that cannot be extended. An expired booking (ADR 13) is confirmed again first.</summary>
    public static readonly IReadOnlyList<string> ClosedStatuses = ["completed", "cancelled", "rejected", "expired"];

    /// <summary>The new status, or null when it is not one of <see cref="Statuses"/>.</summary>
    public static string? ReadStatus(JsonElement body) =>
        body.TryGetProperty("status", out var value) && value.ValueKind == JsonValueKind.String
        && Statuses.Contains(value.GetString()!, StringComparer.Ordinal)
            ? value.GetString()
            : null;

    /// <summary>
    /// Admin notes to store, or null to keep the current ones (<c>admin_notes || null</c>). Express
    /// also stores numbers and answers values too long for the TEXT column with a MySQL 500.
    /// </summary>
    public static (string? Notes, string? Error) ReadAdminNotes(JsonElement body)
    {
        var reader = new BodyReader(body);
        var notes = reader.OptionalText("admin_notes", BodyReader.TextColumnBytes);
        return (notes, reader.Error);
    }

    /// <summary><c>Number(extra_days)</c> when it is a whole number from 1 to 365, otherwise null.</summary>
    public static int? ReadExtraDays(JsonElement body)
    {
        if (!body.TryGetProperty("extra_days", out var value) || JsNumber(value) is not { } days)
        {
            return null;
        }

        return days is >= 1 and <= 365 && Math.Floor(days) == days ? (int)days : null;
    }

    /// <summary>JavaScript's <c>Number(value)</c> for JSON values; NaN is null.</summary>
    private static double? JsNumber(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number => value.TryGetDouble(out var number) && double.IsFinite(number) ? number : null,
        JsonValueKind.String => FromText(value.GetString()!),
        JsonValueKind.True => 1,
        JsonValueKind.False or JsonValueKind.Null => 0,
        // [x] converts through its text, so ["3"] and [3] are 3; anything longer or deeper is NaN here.
        JsonValueKind.Array when value.GetArrayLength() == 0 => 0,
        JsonValueKind.Array when value.GetArrayLength() == 1 && value[0].ValueKind is JsonValueKind.Number or JsonValueKind.String =>
            FromText(value[0].ValueKind == JsonValueKind.String ? value[0].GetString()! : value[0].GetRawText()),
        _ => null,
    };

    private static double? FromText(string text)
    {
        var trimmed = JsonValidator.JsTrim(text);
        if (trimmed.Length == 0)
        {
            return 0;
        }

        if (trimmed.Length > 2 && trimmed[0] == '0' && char.ToLowerInvariant(trimmed[1]) is 'x' or 'o' or 'b')
        {
            var radix = char.ToLowerInvariant(trimmed[1]) switch { 'x' => 16, 'o' => 8, _ => 2 };
            try
            {
                return Convert.ToInt64(trimmed[2..], radix);
            }
            catch (Exception exception) when (exception is FormatException or OverflowException or ArgumentException)
            {
                return null;
            }
        }

        return double.TryParse(trimmed, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out var number)
            && double.IsFinite(number)
                ? number
                : null;
    }
}

public interface IAdminReservationRepository
{
    Task<AdminReservationPage> ListAsync(string tenantId, AdminReservationFilter filter, Paging paging, CancellationToken cancellationToken);

    /// <summary>
    /// Every car, by brand and model, with the bookings that hold it. For a scoped member
    /// (<paramref name="branchIds"/> not null, ADR 18): only bookings picked up or returned at their
    /// branches, and only the cars of those bookings and the cars based at their branches.
    /// </summary>
    Task<IReadOnlyList<CarCalendar>> CalendarAsync(string tenantId, IReadOnlyList<string>? branchIds, CancellationToken cancellationToken);

    /// <summary>
    /// Changes the status under the car's lock, refusing a change to a status that holds the car
    /// when the car is off sale or the dates overlap another booking. Completing an account's
    /// booking earns its loyalty points once, in the same transaction.
    /// </summary>
    /// <exception cref="ReservationException">The reservation is missing or the car is not free.</exception>
    Task<StatusChange> UpdateStatusAsync(string tenantId, string id, string status, string? adminNotes, CancellationToken cancellationToken);

    /// <summary>Extends the booking under the car's lock and returns it with the changes made.</summary>
    /// <exception cref="ReservationException">The reservation is missing, closed, or the new dates overlap.</exception>
    Task<(AdminReservation Reservation, IReadOnlyDictionary<string, object> Changes)> ExtendAsync(string tenantId, string id, int extraDays, CancellationToken cancellationToken);

    Task<AdminCreatedReservation> GetCreatedAsync(string tenantId, string id, CancellationToken cancellationToken);

    /// <summary>The booking, its extras and the company settings for its invoice, or null.</summary>
    Task<InvoiceData?> GetInvoiceAsync(string tenantId, string id, CancellationToken cancellationToken);
}
