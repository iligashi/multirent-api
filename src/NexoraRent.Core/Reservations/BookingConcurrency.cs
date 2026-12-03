using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NexoraRent.Core.Reservations;

/// <summary>How long an unanswered <c>pending</c> booking holds its car (ADR 13).</summary>
public static class BookingHolds
{
    /// <summary>The owner's choice (December 2026): a day for staff to confirm.</summary>
    public const int PendingHoldHours = 24;
}

/// <summary>Time a company keeps free after every booking of a car, for cleaning and inspection (ADR 13).</summary>
public static class Turnaround
{
    /// <summary>The company setting, in minutes; stored as JSON text like every setting.</summary>
    public const string SettingKey = "turnaround_minutes";

    public const int MaxMinutes = 1440;

    public static readonly string InvalidMessage = $"{SettingKey} must be a whole number of minutes from 0 to {MaxMinutes}";

    /// <summary>True when <paramref name="value"/> is a valid setting value: a whole number from 0 to <see cref="MaxMinutes"/>.</summary>
    public static bool IsValid(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var minutes) && minutes is >= 0 and <= MaxMinutes;

    /// <summary>The minutes in a stored setting; 0 when it is missing or not valid.</summary>
    public static int FromSetting(string? json) =>
        int.TryParse(json, NumberStyles.None, CultureInfo.InvariantCulture, out var minutes) && minutes <= MaxMinutes ? minutes : 0;

    /// <summary>
    /// The time another booking must stay out of: the booking widened by the turnaround on both
    /// sides, so a clash is found whichever of the two bookings comes first.
    /// </summary>
    public static (DateTime From, DateTime To) Window(DateTime pickup, DateTime dropoff, int minutes) =>
        (pickup.AddMinutes(-minutes), dropoff.AddMinutes(minutes));
}

/// <summary>A booking request's <c>Idempotency-Key</c>, who sent it and what it asked for (ADR 13).</summary>
public sealed record IdempotentRequest(string Key, string Sender, string Hash);

public static partial class IdempotencyKeys
{
    public const string Header = "Idempotency-Key";
    public const string ReplayedHeader = "Idempotent-Replayed";
    public const string InvalidMessage = "Idempotency-Key must be 8 to 100 letters, digits, '-' or '_'";
    public const string ReusedMessage = "This Idempotency-Key was already used for a different booking";
    public const string ReusedCode = "idempotency_key_reused";
    public const string InProgressMessage = "A booking with this Idempotency-Key is already being made; try again shortly";

    /// <summary>How long a key is remembered.</summary>
    public const int KeptHours = 24;

    public static bool IsValid(string? key) => key is not null && KeyPattern().IsMatch(key);

    /// <summary>
    /// A request for <paramref name="booking"/> sent by <paramref name="sender"/>, or null without a key.
    /// The sender is part of the request so nobody can replay another person's key to read their booking.
    /// </summary>
    public static IdempotentRequest? For(string? key, string sender, NewReservation booking) =>
        key is null ? null : new IdempotentRequest(key, sender, Hash(booking));

    /// <summary>A SHA-256 of everything that decides the booking, in a fixed order.</summary>
    public static string Hash(NewReservation booking)
    {
        ArgumentNullException.ThrowIfNull(booking);
        var canonical = JsonSerializer.Serialize(new object?[]
        {
            booking.CarId,
            booking.BrandId,
            booking.Period.Pickup.ToString(BookingPeriod.Format, CultureInfo.InvariantCulture),
            booking.Period.Dropoff.ToString(BookingPeriod.Format, CultureInfo.InvariantCulture),
            booking.PickupLocation,
            booking.DropoffLocation,
            booking.Status,
            booking.GuestName,
            booking.GuestEmail,
            booking.GuestPhone,
            booking.Notes,
            booking.AdminNotes,
            booking.Extras
                .OrderBy(extra => extra.ExtraId, StringComparer.Ordinal)
                .Select(extra => $"{extra.ExtraId}:{extra.Quantity.ToString(CultureInfo.InvariantCulture)}")
                .ToArray(),
        });
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{8,100}$", RegexOptions.CultureInvariant)]
    private static partial Regex KeyPattern();
}

/// <summary>A booking that was made, or the one an earlier request with the same key made.</summary>
public sealed record BookingResult(Reservation Reservation, bool Replayed);

/// <summary>What one run of the hold job changed.</summary>
public sealed record HoldSweep(int Expired, int KeysForgotten);

/// <summary>The upkeep of booking holds and idempotency keys (ADR 13), for every company.</summary>
public interface IBookingHoldRepository
{
    /// <summary>
    /// Marks <c>expired</c> every pending booking whose hold ran out, and forgets idempotency keys
    /// older than <see cref="IdempotencyKeys.KeptHours"/>.
    /// </summary>
    Task<HoldSweep> SweepAsync(CancellationToken cancellationToken);
}
