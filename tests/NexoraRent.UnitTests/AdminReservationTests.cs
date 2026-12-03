using System.Text.Json;
using NexoraRent.Core.Reservations;

namespace NexoraRent.UnitTests;

public class AdminReservationTests
{
    private const string Id = "11111111-1111-4111-8111-111111111111";
    private const string Trip = $$"""
        "car_id":"{{Id}}","pickup_location":"{{Id}}","dropoff_location":"{{Id}}","pickup_date":"2030-01-01T10:00:00","dropoff_date":"2030-01-03T10:00:00"
        """;

    private static readonly DateTime Pickup = new(2030, 1, 1, 10, 0, 0);

    [Fact]
    public void An_extension_scales_each_extra_line_and_takes_off_the_discount()
    {
        var extension = ReservationExtensions.Extend(
            new ExtensionInput(Pickup, Pickup.AddDays(3), 3, 35.00m, 10.00m, 25.00m, [10.00m, 15.00m]), 2);

        Assert.Equal(Pickup.AddDays(5), extension.NewDropoff);
        Assert.Equal(5, extension.NewTotalDays);
        // 10.00 * 5 / 3 = 16.666… and 15.00 * 5 / 3 = 25.00, rounded half up to cents.
        Assert.Equal([16.67m, 25.00m], extension.NewExtraLinePrices);
        Assert.Equal(41.67m, extension.NewExtrasTotal);
        Assert.Equal((35.00m * 5) + 41.67m - 10.00m, extension.NewTotalPrice);
    }

    [Fact]
    public void Without_extra_lines_the_extras_total_scales_and_a_part_day_counts_as_a_day()
    {
        var extension = ReservationExtensions.Extend(
            new ExtensionInput(Pickup, Pickup.AddDays(2).AddHours(-1), 2, 20.00m, null, 9.99m, []), 1);

        Assert.Equal(3, extension.NewTotalDays);
        Assert.Equal(14.99m, extension.NewExtrasTotal); // 9.99 * 3 / 2 = 14.985, half up.
        Assert.Equal(74.99m, extension.NewTotalPrice);
    }

    [Fact]
    public void A_discount_larger_than_the_price_leaves_nothing_to_pay()
    {
        var extension = ReservationExtensions.Extend(new ExtensionInput(Pickup, Pickup.AddDays(1), 1, 20.00m, 500.00m, null, []), 1);

        Assert.Equal(0m, extension.NewTotalPrice);
        Assert.Equal(0m, extension.NewExtrasTotal);
    }

    [Theory]
    [InlineData("""{"extra_days":3}""", 3)]
    [InlineData("""{"extra_days":3.0}""", 3)]
    [InlineData("""{"extra_days":" 7 "}""", 7)]
    [InlineData("""{"extra_days":"0x10"}""", 16)]
    [InlineData("""{"extra_days":"1e2"}""", 100)]
    [InlineData("""{"extra_days":true}""", 1)]
    [InlineData("""{"extra_days":["4"]}""", 4)]
    [InlineData("""{"extra_days":365}""", 365)]
    [InlineData("""{"extra_days":366}""", null)]
    [InlineData("""{"extra_days":0}""", null)]
    [InlineData("""{"extra_days":2.5}""", null)]
    [InlineData("""{"extra_days":""}""", null)]
    [InlineData("""{"extra_days":"two"}""", null)]
    [InlineData("""{"extra_days":null}""", null)]
    [InlineData("""{"extra_days":[1,2]}""", null)]
    [InlineData("""{"extra_days":{}}""", null)]
    [InlineData("{}", null)]
    public void Extra_days_are_read_like_javascript_numbers(string body, int? expected) =>
        Assert.Equal(expected, AdminReservationRequest.ReadExtraDays(Parse(body)));

    [Theory]
    [InlineData("""{"status":"rejected"}""", "rejected")]
    [InlineData("""{"status":"lost"}""", null)]
    [InlineData("""{"status":["completed"]}""", null)]
    [InlineData("{}", null)]
    public void Only_known_statuses_are_read(string body, string? expected) =>
        Assert.Equal(expected, AdminReservationRequest.ReadStatus(Parse(body)));

    [Fact]
    public void Empty_admin_notes_keep_the_current_ones_and_others_must_be_text()
    {
        Assert.Equal((null, null), AdminReservationRequest.ReadAdminNotes(Parse("""{"admin_notes":""}""")));
        Assert.Equal(("Late return", null), AdminReservationRequest.ReadAdminNotes(Parse("""{"admin_notes":"Late return"}""")));
        Assert.StartsWith("admin_notes must be text", AdminReservationRequest.ReadAdminNotes(Parse("""{"admin_notes":5}""")).Error, StringComparison.Ordinal);
    }

    [Fact]
    public void A_staff_booking_stores_the_customer_as_the_guest_and_is_confirmed_by_default()
    {
        var (reservation, issues) = ReservationRequest.ReadAdmin(Parse(
            $$"""{{{Trip}},"customer_name":" Arta ","customer_phone":"+383 44","admin_notes":"VIP","guest_name":"ignored"}"""));

        Assert.Empty(issues);
        Assert.NotNull(reservation);
        Assert.Equal(("Arta", null, "+383 44"), (reservation.GuestName, reservation.GuestEmail, reservation.GuestPhone));
        Assert.Equal(("confirmed", "VIP"), (reservation.Status, reservation.AdminNotes));
    }

    [Fact]
    public void A_staff_booking_may_be_pending()
    {
        var (reservation, _) = ReservationRequest.ReadAdmin(Parse($$"""{{{Trip}},"customer_name":"Arta","status":"pending"}"""));

        Assert.Equal("pending", reservation?.Status);
    }

    [Fact]
    public void A_staff_booking_cannot_start_active_before_the_drivers_are_checked()
    {
        var (reservation, issues) = ReservationRequest.ReadAdmin(Parse($$"""{{{Trip}},"customer_name":"Arta","status":"active"}"""));

        Assert.Null(reservation);
        Assert.Equal(["status"], issues.Select(i => i.Field));
    }

    [Fact]
    public void A_staff_booking_needs_a_customer_name_and_reports_issues_in_zod_order()
    {
        var (reservation, issues) = ReservationRequest.ReadAdmin(Parse(
            $$"""{{{Trip}},"customer_name":"  ","customer_email":"not-an-email","extras":[{"extra_id":"{{Id}}"},{"extra_id":"{{Id}}"}]}"""));

        Assert.Null(reservation);
        Assert.Equal(["customer_name", "customer_email", "extras"], issues.Select(i => i.Field));
    }

    [Fact]
    public void An_unknown_status_is_one_issue_that_skips_the_refinements()
    {
        var (_, issues) = ReservationRequest.ReadAdmin(Parse(
            $$"""{{{Trip}},"customer_name":"Arta","status":"completed","extras":[{"extra_id":"{{Id}}"},{"extra_id":"{{Id}}"}]}"""));

        var issue = Assert.Single(issues);
        Assert.Equal(("status", "Invalid option: expected one of \"pending\"|\"confirmed\""), (issue.Field, issue.Message));
    }

    private static JsonElement Parse(string json) => JsonElement.Parse(json);
}
