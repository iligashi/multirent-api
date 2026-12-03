using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Dapper;

namespace NexoraRent.IntegrationTests;

/// <summary>
/// The reservation routes of <c>/admin</c>. Every test books its own dates in 2032, so tests that
/// run at the same time never hold the same car on the same days.
/// </summary>
[Collection(FleetTests.Name)] // the calendar lists every car
public class AdminReservationApiTests(ApiFixture api)
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private HttpClient Client => api.CreateClient();

    private static string Staff => TestData.AccessToken(TestData.StaffId);

    [Fact]
    public async Task Customers_cannot_use_the_admin_reservation_routes()
    {
        var customer = TestData.CustomerToken(TestData.CustomerId);
        foreach (var (method, path) in new[]
        {
            (HttpMethod.Get, "/api/v1/admin/reservations"),
            (HttpMethod.Get, "/api/v1/admin/reservations/calendar"),
            (HttpMethod.Post, "/api/v1/admin/reservations"),
            (HttpMethod.Put, $"/api/v1/admin/reservations/{TestData.OtherCustomersBookingId}/status"),
            (HttpMethod.Put, $"/api/v1/admin/reservations/{TestData.OtherCustomersBookingId}/extend"),
        })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(method, path, customer, "{}")).StatusCode);
        }
    }

    [Fact]
    public async Task Staff_book_for_a_customer_and_find_the_booking_again()
    {
        var created = await SendAsync(HttpMethod.Post, "/api/v1/admin/reservations", Staff, Booking(TestData.SkodaId, "2032-01-10T10:00:00", "2032-01-12T10:00:00",
            """ "customer_name":"Walk-in Customer","customer_phone":"+38349000001","admin_notes":"Paid cash","extras":[{"extra_id":"ffffffff-0000-4000-8000-000000000001","quantity":2}]"""));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var reservation = (await ReadAsync(created)).GetProperty("reservation");
        Assert.Equal("confirmed", reservation.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, reservation.GetProperty("user_id").ValueKind);
        Assert.Equal("Walk-in Customer", reservation.GetProperty("guest_name").GetString());
        Assert.Equal("Paid cash", reservation.GetProperty("admin_notes").GetString());
        Assert.Equal("Skoda", reservation.GetProperty("brand").GetString());
        Assert.False(string.IsNullOrEmpty(reservation.GetProperty("pickup_location_name").GetString()));
        Assert.Equal(20.00m, reservation.GetProperty("extras_total").GetDecimal()); // 5.00 a day, 2 days, 2 of them.
        var number = reservation.GetProperty("reservation_no").GetString()!;

        var page = await ReadAsync(await SendAsync(HttpMethod.Get, $"/api/v1/admin/reservations?search={number}&status=confirmed&car_id={TestData.SkodaId}", Staff));
        var found = Assert.Single(page.GetProperty("reservations").EnumerateArray());
        Assert.Equal(1, page.GetProperty("total").GetInt32());
        Assert.Equal(1, page.GetProperty("page").GetInt32());
        Assert.Equal("Walk-in Customer", found.GetProperty("customer_name").GetString());
        Assert.Equal("+38349000001", found.GetProperty("customer_phone").GetString());
        Assert.Equal("Octavia", found.GetProperty("model").GetString());

        var account = await ReadAsync(await SendAsync(HttpMethod.Get, "/api/v1/admin/reservations?search=DRC-1&status=all&limit=100", Staff));
        var drc1 = account.GetProperty("reservations").EnumerateArray().Single(r => r.GetProperty("reservation_no").GetString() == "DRC-1");
        Assert.Equal("Arta Krasniqi", drc1.GetProperty("customer_name").GetString());
        Assert.Equal("customer@example.test", drc1.GetProperty("customer_email").GetString());

        var taken = await SendAsync(HttpMethod.Post, "/api/v1/admin/reservations", Staff, Booking(TestData.SkodaId, "2032-01-11T10:00:00", "2032-01-13T10:00:00", """ "customer_name":"Second" """));
        Assert.Equal(HttpStatusCode.Conflict, taken.StatusCode);
        Assert.Equal("Car is not available for selected dates", await ErrorAsync(taken));
    }

    [Fact]
    public async Task A_bad_staff_booking_gets_the_validation_body()
    {
        var response = await SendAsync(HttpMethod.Post, "/api/v1/admin/reservations", Staff,
            Booking(TestData.SkodaId, "2032-02-10T10:00:00", "2032-02-12T10:00:00", """ "customer_name":"","status":"completed" """));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await ReadAsync(response);
        Assert.Equal("Validation failed", body.GetProperty("error").GetString());
        Assert.Equal(["customer_name", "status"], body.GetProperty("errors").EnumerateArray().Select(e => e.GetProperty("field").GetString()));
    }

    [Fact]
    public async Task A_status_change_is_checked_saved_audited_and_logged_for_whatsapp()
    {
        const string phone = "+38349000002";
        await SetTemplateAsync("status_change", "Your booking {{reservation_no}} is now {{status}}");
        var id = await BookAsync(TestData.SkodaId, "2032-03-10T10:00:00", "2032-03-12T10:00:00", "pending", phone);

        Assert.Equal("Invalid status", await ErrorAsync(await SendAsync(HttpMethod.Put, $"/api/v1/admin/reservations/{id}/status", Staff, """{"status":"lost"}""")));
        var missing = await SendAsync(HttpMethod.Put, $"/api/v1/admin/reservations/{Guid.NewGuid()}/status", Staff, """{"status":"active"}""");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("Reservation not found", await ErrorAsync(missing));

        // Keys go only to checked drivers (ADR 12).
        var notCleared = await SendAsync(HttpMethod.Put, $"/api/v1/admin/reservations/{id}/status", Staff, """{"status":"active"}""");
        Assert.Equal(HttpStatusCode.Conflict, notCleared.StatusCode);
        Assert.Equal("Drivers are not cleared for pick-up: no_primary_driver", await ErrorAsync(notCleared));
        await AddClearedDriverAsync(id);

        var changed = (await ReadAsync(await SendAsync(HttpMethod.Put, $"/api/v1/admin/reservations/{id}/status", Staff, """{"status":"active","admin_notes":"Keys handed over"}""")))
            .GetProperty("reservation");
        Assert.Equal("active", changed.GetProperty("status").GetString());
        Assert.Equal("Keys handed over", changed.GetProperty("admin_notes").GetString());
        Assert.Equal(phone, changed.GetProperty("customer_phone").GetString());

        // Empty notes keep the ones saved before.
        var kept = (await ReadAsync(await SendAsync(HttpMethod.Put, $"/api/v1/admin/reservations/{id}/status", Staff, """{"status":"active","admin_notes":""}""")))
            .GetProperty("reservation");
        Assert.Equal("Keys handed over", kept.GetProperty("admin_notes").GetString());

        await using var db = await api.OpenDatabaseAsync();
        var summary = await db.QueryFirstAsync<string>(
            "SELECT change_summary FROM admin_audit_log WHERE target_id = @id AND method = 'PUT' AND status_code = 200 ORDER BY id LIMIT 1", new { id });
        // A JSON column: MySQL 8 stores the keys in its own order, so compare values.
        using var change = JsonDocument.Parse(summary);
        var status = change.RootElement.GetProperty("status");
        Assert.Equal(("pending", "active"), (status.GetProperty("from").GetString(), status.GetProperty("to").GetString()));
        Assert.Equal(2, await db.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM notification_log WHERE reservation_id = @id AND recipient = @phone AND type = 'status_change'", new { id, phone }));
    }

    [Fact]
    public async Task A_booking_cannot_be_reopened_over_another_or_on_a_car_off_sale()
    {
        var cancelled = await BookAsync(TestData.BmwId, "2032-04-10T10:00:00", "2032-04-14T10:00:00", "pending");
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, $"/api/v1/admin/reservations/{cancelled}/status", Staff, """{"status":"cancelled"}""")).StatusCode);
        await BookAsync(TestData.BmwId, "2032-04-12T10:00:00", "2032-04-16T10:00:00", "confirmed");

        var reopened = await SendAsync(HttpMethod.Put, $"/api/v1/admin/reservations/{cancelled}/status", Staff, """{"status":"confirmed"}""");
        Assert.Equal(HttpStatusCode.Conflict, reopened.StatusCode);
        Assert.Equal("Car is not available for selected dates", await ErrorAsync(reopened));

        var offSale = await InsertBookingAsync(TestData.FiatId, null, "2032-04-20 10:00:00", "2032-04-22 10:00:00", "cancelled", 40.00m);
        var refused = await SendAsync(HttpMethod.Put, $"/api/v1/admin/reservations/{offSale}/status", Staff, """{"status":"pending"}""");
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("Car is not available", await ErrorAsync(refused));
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, $"/api/v1/admin/reservations/{offSale}/status", Staff, """{"status":"rejected"}""")).StatusCode);
    }

    [Fact]
    public async Task Completing_an_account_booking_earns_its_points_once()
    {
        var userId = await CreateCustomerAsync();
        var id = await InsertBookingAsync(TestData.GolfId, userId, "2032-05-10 10:00:00", "2032-05-12 10:00:00", "active", 123.45m);
        await AddClearedDriverAsync(id);

        foreach (var status in new[] { "completed", "active", "completed", "completed" })
        {
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, $"/api/v1/admin/reservations/{id}/status", Staff, $$"""{"status":"{{status}}"}""")).StatusCode);
        }

        await using var db = await api.OpenDatabaseAsync();
        var account = await db.QuerySingleAsync<(int Balance, int Lifetime, string Tier)>(
            "SELECT points_balance, lifetime_points, tier FROM loyalty_accounts WHERE customer_account_id = @userId", new { userId });
        Assert.Equal((123, 123, "bronze"), account);
        Assert.Equal(123, await db.ExecuteScalarAsync<int>("SELECT loyalty_points_earned FROM reservations WHERE id = @id", new { id }));
        Assert.Equal(1, await db.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM loyalty_transactions WHERE reservation_id = @id AND type = 'earn' AND points = 123", new { id }));
    }

    [Fact]
    public async Task Extending_moves_the_dropoff_and_reprices_the_booking()
    {
        var id = await BookAsync(TestData.GolfId, "2032-06-10T10:00:00", "2032-06-12T10:00:00", "confirmed", extras: true);

        foreach (var days in new[] { "0", "366", "\"soon\"", "1.5" })
        {
            var refused = await SendAsync(HttpMethod.Put, $"/api/v1/admin/reservations/{id}/extend", Staff, $$"""{"extra_days":{{days}}}""");
            Assert.Equal("Please provide a valid number of days (1-365)", await ErrorAsync(refused));
        }

        var extended = (await ReadAsync(await SendAsync(HttpMethod.Put, $"/api/v1/admin/reservations/{id}/extend", Staff, """{"extra_days":"3"}""")))
            .GetProperty("reservation");
        Assert.Equal(new DateTime(2032, 6, 15, 10, 0, 0), extended.GetProperty("dropoff_date").GetDateTime());
        Assert.Equal(5, extended.GetProperty("total_days").GetInt32());
        Assert.Equal(25.00m, extended.GetProperty("extras_total").GetDecimal()); // GPS at 5.00 a day.
        // The daily rate is read back: a seasonal price another test sets may apply.
        var total = (extended.GetProperty("daily_rate").GetDecimal() * 5) + 25.00m;
        Assert.Equal(total, extended.GetProperty("total_price").GetDecimal());
        Assert.Equal("Volkswagen", extended.GetProperty("brand").GetString());

        await using var db = await api.OpenDatabaseAsync();
        Assert.Equal(25.00m, await db.ExecuteScalarAsync<decimal>("SELECT SUM(price) FROM reservation_extras WHERE reservation_id = @id", new { id }));
        using var summary = JsonDocument.Parse(await db.QueryFirstAsync<string>(
            "SELECT change_summary FROM admin_audit_log WHERE target_id = @id AND action LIKE '%extend' AND status_code = 200 ORDER BY id LIMIT 1", new { id }));
        Assert.Equal("2032-06-12 10:00:00", summary.RootElement.GetProperty("dropoff_date").GetProperty("from").GetString());
        Assert.Equal("2032-06-15 10:00:00", summary.RootElement.GetProperty("dropoff_date").GetProperty("to").GetString());
        Assert.Equal(2, summary.RootElement.GetProperty("total_days").GetProperty("from").GetInt32());
        Assert.Equal(total.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture), summary.RootElement.GetProperty("total_price").GetProperty("to").GetString());

        await BookAsync(TestData.GolfId, "2032-06-16T10:00:00", "2032-06-18T10:00:00", "pending");
        var overlapping = await SendAsync(HttpMethod.Put, $"/api/v1/admin/reservations/{id}/extend", Staff, """{"extra_days":2}""");
        Assert.Equal(HttpStatusCode.Conflict, overlapping.StatusCode);
        Assert.Equal("Car is not available for the extended dates", await ErrorAsync(overlapping));

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, $"/api/v1/admin/reservations/{id}/status", Staff, """{"status":"cancelled"}""")).StatusCode);
        var closed = await SendAsync(HttpMethod.Put, $"/api/v1/admin/reservations/{id}/extend", Staff, """{"extra_days":1}""");
        Assert.Equal(HttpStatusCode.BadRequest, closed.StatusCode);
        Assert.Equal("Cannot extend a cancelled reservation", await ErrorAsync(closed));

        var missing = await SendAsync(HttpMethod.Put, $"/api/v1/admin/reservations/{Guid.NewGuid()}/extend", Staff, """{"extra_days":1}""");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task The_calendar_lists_every_car_with_the_bookings_that_hold_it()
    {
        var held = await BookAsync(TestData.BmwId, "2032-07-10T10:00:00", "2032-07-12T10:00:00", "pending");
        var released = await BookAsync(TestData.BmwId, "2032-07-20T10:00:00", "2032-07-22T10:00:00", "pending");
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, $"/api/v1/admin/reservations/{released}/status", Staff, """{"status":"rejected"}""")).StatusCode);

        var calendar = (await ReadAsync(await SendAsync(HttpMethod.Get, "/api/v1/admin/reservations/calendar", Staff))).GetProperty("calendar").EnumerateArray().ToList();

        await using var db = await api.OpenDatabaseAsync();
        Assert.Equal(await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM cars WHERE tenant_id = (SELECT id FROM tenants ORDER BY created_at, id LIMIT 1)"), calendar.Count);
        var bmw = calendar.Single(c => c.GetProperty("car_id").GetString() == TestData.BmwId);
        Assert.Equal("BMW X5", bmw.GetProperty("car_name").GetString());
        var bookings = bmw.GetProperty("reservations").EnumerateArray().ToList();
        var booking = bookings.Single(b => b.GetProperty("id").GetString() == held);
        Assert.Equal(new DateTime(2032, 7, 10, 10, 0, 0), booking.GetProperty("start").GetDateTime());
        Assert.Equal("Calendar Customer", booking.GetProperty("customer").GetString());
        Assert.DoesNotContain(bookings, b => b.GetProperty("id").GetString() == released);
        Assert.All(bookings, b => Assert.True(b.GetProperty("status").GetString() is not ("cancelled" or "rejected")));
    }

    [Fact]
    public async Task The_invoice_is_a_pdf_shown_inline()
    {
        var id = await BookAsync(TestData.SkodaId, "2032-08-10T10:00:00", "2032-08-12T10:00:00", "confirmed", extras: true);
        await using var db = await api.OpenDatabaseAsync();
        var number = await db.QuerySingleAsync<string>("SELECT reservation_no FROM reservations WHERE id = @id", new { id });

        var response = await SendAsync(HttpMethod.Get, $"/api/v1/admin/reservations/{id}/invoice", Staff);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/pdf", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal($"inline; filename=invoice-{number}.pdf", response.Content.Headers.ContentDisposition?.ToString());
        var pdf = Encoding.Latin1.GetString(await response.Content.ReadAsByteArrayAsync(Cancel));
        Assert.StartsWith("%PDF-1.3", pdf, StringComparison.Ordinal);
        Assert.Contains($"(#{number}) Tj", pdf, StringComparison.Ordinal);
        Assert.Contains("(Calendar Customer) Tj", pdf, StringComparison.Ordinal);
        Assert.Contains("(GPS Navigation) Tj", pdf, StringComparison.Ordinal);

        var missing = await SendAsync(HttpMethod.Get, $"/api/v1/admin/reservations/{Guid.NewGuid()}/invoice", Staff);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("Reservation not found", await ErrorAsync(missing));
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Get, $"/api/v1/admin/reservations/{id}/invoice", TestData.CustomerToken(TestData.CustomerId))).StatusCode);
    }

    private static string Booking(string carId, string pickup, string dropoff, string more) =>
        $$"""{"car_id":"{{carId}}","pickup_location":"{{TestData.DrenasId}}","dropoff_location":"{{TestData.AirportId}}","pickup_date":"{{pickup}}","dropoff_date":"{{dropoff}}",{{more}}}""";

    /// <summary>A primary driver who passes every pick-up rule for a rental in 2032.</summary>
    private async Task AddClearedDriverAsync(string reservationId)
    {
        await using var db = await api.OpenDatabaseAsync();
        await db.ExecuteAsync("""
            INSERT INTO rental_drivers (id, tenant_id, reservation_id, is_primary, full_name, date_of_birth, licence_number, licence_country,
              licence_categories, licence_issued_on, licence_expires_on, id_document_type, id_document_number, id_document_expires_on,
              check_result, check_failures, checked_at)
            SELECT UUID(), tenant_id, id, TRUE, 'Arta Krasniqi', '1990-04-02', 'KS-123456', 'XK',
              'B', '2010-05-01', '2040-05-01', 'kosovo_id', 'ID-998877', '2040-05-01', 'passed', JSON_ARRAY(), UTC_TIMESTAMP()
            FROM reservations WHERE id = @reservationId
            """, new { reservationId });
    }

    private async Task<string> BookAsync(string carId, string pickup, string dropoff, string status, string phone = "+38349000000", bool extras = false)
    {
        var more = $$""" "customer_name":"Calendar Customer","customer_phone":"{{phone}}","status":"{{status}}" """
            + (extras ? $$""","extras":[{"extra_id":"{{TestData.GpsId}}"}]""" : string.Empty);
        var response = await SendAsync(HttpMethod.Post, "/api/v1/admin/reservations", Staff, Booking(carId, pickup, dropoff, more));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await ReadAsync(response)).GetProperty("reservation").GetProperty("id").GetString()!;
    }

    private async Task<string> InsertBookingAsync(string carId, string? userId, string pickup, string dropoff, string status, decimal totalPrice)
    {
        var id = Guid.NewGuid().ToString();
        await using var db = await api.OpenDatabaseAsync();
        await db.ExecuteAsync(
            """
            INSERT INTO reservations (id, tenant_id, reservation_no, customer_account_id, car_id, pickup_date, dropoff_date, status, total_days, daily_rate, total_price)
            VALUES (@id, (SELECT id FROM tenants ORDER BY created_at, id LIMIT 1), @number, @userId, @carId, @pickup, @dropoff, @status, 2, 20.00, @totalPrice)
            """,
            new { id, number = $"T-{id[..8]}", userId, carId, pickup, dropoff, status, totalPrice });
        return id;
    }

    private async Task<string> CreateCustomerAsync()
    {
        var id = Guid.NewGuid().ToString();
        await using var db = await api.OpenDatabaseAsync();
        await db.ExecuteAsync(
            "INSERT INTO customer_accounts (id, tenant_id, email, password_hash, first_name, last_name) VALUES (@id, @tenantId, @email, 'x', 'Loyal', 'Customer')",
            new { id, tenantId = TestData.TenantId, email = $"{id}@example.test" });
        return id;
    }

    private async Task SetTemplateAsync(string type, string body)
    {
        await using var db = await api.OpenDatabaseAsync();
        await db.ExecuteAsync(
            """
            INSERT INTO notification_templates (id, tenant_id, type, channel, template_name, template_body, is_active)
            VALUES (UUID(), (SELECT id FROM tenants ORDER BY created_at, id LIMIT 1), @type, 'whatsapp', @type, @body, true)
            ON DUPLICATE KEY UPDATE template_body = VALUES(template_body), is_active = true
            """,
            new { type, body });
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string token, string? json = null)
    {
        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (json is not null)
        {
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        return await Client.SendAsync(request, Cancel);
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>(Cancel);

    private static async Task<string?> ErrorAsync(HttpResponseMessage response) =>
        (await ReadAsync(response)).GetProperty("error").GetString();
}
