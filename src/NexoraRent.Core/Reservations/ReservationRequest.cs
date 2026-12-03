using System.Text.Json;
using NexoraRent.Core.Validation;

namespace NexoraRent.Core.Reservations;

/// <summary>
/// Reads a booking body with the rules of <c>reservationSchema</c> (signed-in users),
/// <c>guestReservationSchema</c> (guests) and <c>adminReservationSchema</c> (staff) in the Express API.
/// Issues come out in zod's order: the schema's keys in turn, then the object refinements.
/// </summary>
public static class ReservationRequest
{
    public const int MaxExtras = 20;

    /// <summary>
    /// The statuses staff may book with; Express books <c>confirmed</c> when none is sent. Not
    /// <c>active</c>: keys are handed over only after the drivers are checked (ADR 12).
    /// </summary>
    public static readonly IReadOnlyList<string> AdminStatuses = ["pending", "confirmed"];

    private const string DateMessage = "Use a valid local date and time (YYYY-MM-DDTHH:mm:ss)";
    private const string AdminDefaultStatus = "confirmed";

    private static readonly StringRules Date = new() { Refine = BookingPeriod.IsValidLocalDateTime, RefineMessage = DateMessage };
    private static readonly StringRules Notes = new() { Required = false, MaxLength = 5000 };

    public static (NewReservation? Reservation, IReadOnlyList<ValidationIssue> Issues) Read(JsonElement body, bool isGuest)
    {
        var v = new JsonValidator();
        var trip = Trip.Read(v, body);
        var guestName = v.ReadString(body, "guest_name", new StringRules { Required = isGuest, Trim = true, MinLength = 1, MaxLength = 200 });
        var guestEmail = v.ReadString(body, "guest_email", new StringRules { Required = isGuest, Trim = true, Format = StringFormat.Email, MaxLength = 255 });
        var guestPhone = v.ReadString(body, "guest_phone", new StringRules { Required = isGuest, Trim = true, MinLength = isGuest ? 8 : null, MaxLength = 30 });
        var notes = v.ReadString(body, "notes", Notes);
        var extras = ReadExtras(v, body);

        return Finish(v, body, trip, reservation => reservation with
        {
            GuestName = NullIfEmpty(guestName),
            GuestEmail = NullIfEmpty(guestEmail),
            GuestPhone = NullIfEmpty(guestPhone),
            Notes = NullIfEmpty(notes),
            Extras = extras,
        });
    }

    /// <summary>
    /// <c>POST /admin/reservations</c>: the customer's details are stored as the guest's, and the
    /// booking is <c>confirmed</c> unless another of <see cref="AdminStatuses"/> is sent.
    /// </summary>
    public static (NewReservation? Reservation, IReadOnlyList<ValidationIssue> Issues) ReadAdmin(JsonElement body)
    {
        var v = new JsonValidator();
        var trip = Trip.Read(v, body);
        var notes = v.ReadString(body, "notes", Notes);
        var extras = ReadExtras(v, body);
        var customerName = v.ReadString(body, "customer_name", new StringRules { Trim = true, MinLength = 1, MaxLength = 200 });
        var customerEmail = v.ReadString(body, "customer_email", new StringRules { Required = false, Trim = true, Format = StringFormat.Email, MaxLength = 255 });
        var customerPhone = v.ReadString(body, "customer_phone", new StringRules { Required = false, Trim = true, MaxLength = 30 });
        var adminNotes = v.ReadString(body, "admin_notes", Notes);
        var status = v.ReadOptionalEnum(body, "status", AdminStatuses);

        return Finish(v, body, trip, reservation => reservation with
        {
            GuestName = NullIfEmpty(customerName),
            GuestEmail = NullIfEmpty(customerEmail),
            GuestPhone = NullIfEmpty(customerPhone),
            Notes = NullIfEmpty(notes),
            Extras = extras,
            AdminNotes = NullIfEmpty(adminNotes),
            Status = status ?? AdminDefaultStatus,
        });
    }

    private static (NewReservation? Reservation, IReadOnlyList<ValidationIssue> Issues) Finish(
        JsonValidator v, JsonElement body, Trip trip, Func<NewReservation, NewReservation> complete)
    {
        // Object-level refinements (validateUniqueExtras in Express). zod skips them after a type error.
        if (!v.Aborted)
        {
            if (BookingPeriod.IsValidLocalDateTime(trip.PickupDate) && BookingPeriod.IsValidLocalDateTime(trip.DropoffDate)
                && !BookingPeriod.TryParse(trip.PickupDate, trip.DropoffDate, out _))
            {
                v.AddIssue("dropoff_date", "Dropoff date must be after pickup date");
            }

            var extraIds = JsonValidator.RawStrings(body, "extras", "extra_id").ToList();
            if (extraIds.Distinct(StringComparer.Ordinal).Count() != extraIds.Count)
            {
                v.AddIssue("extras", "Each extra may only be selected once");
            }
        }

        if (!v.IsValid || !BookingPeriod.TryParse(trip.PickupDate, trip.DropoffDate, out var period))
        {
            return (null, v.Issues);
        }

        return (complete(new NewReservation
        {
            CarId = trip.CarId!,
            PickupLocation = trip.PickupLocation!,
            DropoffLocation = trip.DropoffLocation!,
            Period = period!,
        }), v.Issues);
    }

    private static List<ExtraSelection> ReadExtras(JsonValidator v, JsonElement body)
    {
        var selections = new List<ExtraSelection>();
        v.ReadObjectArray(body, "extras", MaxExtras, (item, path) =>
        {
            var extraId = v.ReadString(item, "extra_id", StringRules.Uuid, $"{path}.extra_id");
            // quantity defaults to 1 when it is left out (zod .default(1)), not when it is null.
            var quantity = item.TryGetProperty("quantity", out _)
                ? v.ReadInteger(item, "quantity", 1, 20, required: true, $"{path}.quantity")
                : 1;

            if (extraId is not null && quantity is not null)
            {
                selections.Add(new ExtraSelection(extraId, quantity.Value));
            }
        });

        return selections;
    }

    // Express stores `value || null`, so empty strings become NULL.
    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    /// <summary>The first keys of every booking schema: the car, the places and the dates.</summary>
    private sealed record Trip(string? CarId, string? PickupLocation, string? DropoffLocation, string? PickupDate, string? DropoffDate)
    {
        public static Trip Read(JsonValidator v, JsonElement body) => new(
            v.ReadString(body, "car_id", StringRules.Uuid),
            v.ReadString(body, "pickup_location", StringRules.Uuid),
            v.ReadString(body, "dropoff_location", StringRules.Uuid),
            v.ReadString(body, "pickup_date", Date),
            v.ReadString(body, "dropoff_date", Date));
    }
}
