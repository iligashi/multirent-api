using System.Text.Json;
using NexoraRent.Core.Reservations;
using NexoraRent.Core.Settings;

namespace NexoraRent.UnitTests;

/// <summary>Turnaround, idempotency keys and the booking fingerprint (ADR 13).</summary>
public class BookingConcurrencyTests
{
    private static readonly NewReservation Booking = new()
    {
        CarId = "car-1",
        PickupLocation = "loc-1",
        DropoffLocation = "loc-2",
        Period = new BookingPeriod(new DateTime(2032, 6, 10, 9, 0, 0), new DateTime(2032, 6, 14, 9, 0, 0)),
        GuestName = "Arta Krasniqi",
        GuestEmail = "arta@example.test",
        Extras = [new ExtraSelection("gps", 1), new ExtraSelection("seat", 2)],
        BrandId = "brand-1",
    };

    [Fact]
    public void The_turnaround_widens_a_booking_on_both_sides()
    {
        var (from, to) = Turnaround.Window(new DateTime(2032, 6, 10, 9, 0, 0), new DateTime(2032, 6, 14, 9, 0, 0), 90);

        Assert.Equal(new DateTime(2032, 6, 10, 7, 30, 0), from);
        Assert.Equal(new DateTime(2032, 6, 14, 10, 30, 0), to);
    }

    [Theory]
    [InlineData("90", 90)]
    [InlineData("0", 0)]
    [InlineData("1440", 1440)]
    [InlineData("1441", 0)]
    [InlineData("-5", 0)]
    [InlineData("\"90\"", 0)]
    [InlineData("1.5", 0)]
    [InlineData(null, 0)]
    public void A_stored_turnaround_is_read_or_treated_as_none(string? json, int minutes) =>
        Assert.Equal(minutes, Turnaround.FromSetting(json));

    [Theory]
    [InlineData("""{"turnaround_minutes":120}""", null)]
    [InlineData("""{"turnaround_minutes":0}""", null)]
    [InlineData("""{"turnaround_minutes":1441}""", "turnaround_minutes must be a whole number of minutes from 0 to 1440")]
    [InlineData("""{"turnaround_minutes":"120"}""", "turnaround_minutes must be a whole number of minutes from 0 to 1440")]
    [InlineData("""{"turnaround_minutes":1.5}""", "turnaround_minutes must be a whole number of minutes from 0 to 1440")]
    [InlineData("""{"company_name":"any text"}""", null)]
    public void Saving_the_turnaround_setting_is_validated(string body, string? error)
    {
        using var document = JsonDocument.Parse(body);

        Assert.Equal(error, SettingsRequest.Read(document.RootElement).Error);
    }

    [Theory]
    [InlineData("7f3c9a1e-5b2d-4c8e-9f10-2a3b4c5d6e7f", true)]
    [InlineData("booking_1234", true)]
    [InlineData("short", false)]
    [InlineData("has space here", false)]
    [InlineData("quote'injection", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Idempotency_keys_are_short_plain_tokens(string? key, bool valid) =>
        Assert.Equal(valid, IdempotencyKeys.IsValid(key));

    [Fact]
    public void A_key_of_101_characters_is_refused() =>
        Assert.False(IdempotencyKeys.IsValid(new string('a', 101)));

    [Fact]
    public void The_same_booking_has_the_same_fingerprint_whatever_the_order_of_its_extras()
    {
        var reordered = Booking with { Extras = [new ExtraSelection("seat", 2), new ExtraSelection("gps", 1)] };

        Assert.Equal(IdempotencyKeys.Hash(Booking), IdempotencyKeys.Hash(reordered));
        Assert.Equal(64, IdempotencyKeys.Hash(Booking).Length);
    }

    [Fact]
    public void Any_change_that_decides_the_booking_changes_its_fingerprint()
    {
        var original = IdempotencyKeys.Hash(Booking);
        NewReservation[] changed =
        [
            Booking with { CarId = "car-2" },
            Booking with { Period = Booking.Period with { Dropoff = Booking.Period.Dropoff.AddDays(1) } },
            Booking with { DropoffLocation = "loc-1" },
            Booking with { GuestEmail = "other@example.test" },
            Booking with { Extras = [new ExtraSelection("gps", 2), new ExtraSelection("seat", 2)] },
            Booking with { BrandId = "brand-2" },
            Booking with { Status = "confirmed" },
        ];

        Assert.All(changed, booking => Assert.NotEqual(original, IdempotencyKeys.Hash(booking)));
    }

    [Fact]
    public void A_request_without_a_key_has_no_idempotency()
    {
        Assert.Null(IdempotencyKeys.For(null, "guest", Booking));
        Assert.Equal(new IdempotentRequest("booking_1234", "guest", IdempotencyKeys.Hash(Booking)), IdempotencyKeys.For("booking_1234", "guest", Booking));
    }
}
