using Dapper;

namespace NexoraRent.ParityTests;

/// <summary>
/// Compares the reservation routes of <c>/admin</c> on Express and .NET. Each write test books its
/// own guest reservation in 2034 on the first available car (by slug) and removes it afterwards.
/// Loyalty points on completion are left to the integration tests: Express answers with the
/// booking as it was before the points (Known differences).
/// </summary>
[Collection(ParityEnvironment.SharedDatabase)]
public class AdminReservationParityTests
{
    private const string Reservations = "/api/v1/admin/reservations";
    private const string Phone = "+38349777000";

    /// <summary>Stamped by MySQL on each API's own update.</summary>
    private static readonly HashSet<string> UpdatedKeys = new(StringComparer.Ordinal) { "updated_at" };

    /// <summary>Each API makes its own booking.</summary>
    private static readonly HashSet<string> CreatedKeys = new(StringComparer.Ordinal) { "id", "reservation_no", "created_at", "updated_at" };

    [Fact]
    public async Task Access_rules_match()
    {
        var customer = await AdminParity.TokenForRoleAsync("customer");

        await AdminParity.AssertSameAsync(HttpMethod.Get, Reservations, null, token: null);
        await AdminParity.AssertSameAsync(HttpMethod.Get, $"{Reservations}/calendar", null, customer);
        await AdminParity.AssertSameAsync(HttpMethod.Put, $"{Reservations}/{Guid.NewGuid()}/status", """{"status":"confirmed"}""", customer);
    }

    [Fact]
    public async Task Reads_match()
    {
        var staff = await AdminParity.TokenForRoleAsync("staff");
        var carId = await FirstCarAsync();

        // Express leaves the order of bookings made in the same second to MySQL; .NET breaks ties by id.
        foreach (var path in new[]
        {
            $"{Reservations}?search=DRC-PARITY&limit=100",
            $"{Reservations}?status=completed&limit=100",
            $"{Reservations}?status=all&car_id={carId}&limit=100",
            $"{Reservations}?search=Parity%20Customer&limit=100",
            $"{Reservations}?search=no-such-booking",
            $"{Reservations}?status=no-such-status&page=3",
        })
        {
            await AdminParity.AssertSameAsync(HttpMethod.Get, path, null, staff, ignoreArrayOrder: true);
        }

        await AdminParity.AssertSameAsync(HttpMethod.Get, $"{Reservations}/calendar", null, staff, ignoreArrayOrder: true);
    }

    [Fact]
    public async Task Staff_bookings_are_validated_and_made_alike()
    {
        var staff = await AdminParity.TokenForRoleAsync("staff");
        var (carId, locationId, extraId) = await LookupAsync();
        var trip = $"\"car_id\":\"{carId}\",\"pickup_location\":\"{locationId}\",\"dropoff_location\":\"{locationId}\",\"pickup_date\":\"2034-01-10T10:00:00\",\"dropoff_date\":\"2034-01-12T10:00:00\"";

        foreach (var body in new[]
        {
            "{}",
            $$"""{{{trip}}}""",
            $$"""{{{trip}},"customer_name":"  ","customer_email":"nope"}""",
            $$"""{{{trip}},"customer_name":"Parity Walk-in","status":"completed"}""",
            $$"""{{{trip}},"customer_name":"Parity Walk-in","extras":[{"extra_id":"{{extraId}}"},{"extra_id":"{{extraId}}"}]}""",
            $$"""{"car_id":"{{Guid.NewGuid()}}","pickup_location":"{{locationId}}","dropoff_location":"{{locationId}}","pickup_date":"2034-01-10T10:00:00","dropoff_date":"2034-01-12T10:00:00","customer_name":"Parity Walk-in"}""",
        })
        {
            await AdminParity.AssertSameAsync(HttpMethod.Post, Reservations, body, staff);
        }

        var made = new List<string>();
        try
        {
            var booking = $$"""{{{trip}},"customer_name":" Parity Walk-in ","customer_phone":"{{Phone}}","admin_notes":"Parity made","notes":"","extras":[{"extra_id":"{{extraId}}","quantity":2}]}""";
            var express = await AdminParity.SendAsync(ParityEnvironment.ExpressUrl!, HttpMethod.Post, Reservations, booking, staff);
            Assert.Equal(201, express.Status);
            var expressId = express.Body.GetProperty("reservation").GetProperty("id").GetString()!;
            made.Add(expressId);

            // Free the dates again so .NET can book the same trip.
            await SetStatusAsync(expressId, "cancelled");
            var dotnet = await AdminParity.SendAsync(ParityEnvironment.DotnetUrl!, HttpMethod.Post, Reservations, booking, staff);
            Assert.Equal(201, dotnet.Status);
            made.Add(dotnet.Body.GetProperty("reservation").GetProperty("id").GetString()!);

            await SetStatusAsync(expressId, "confirmed");
            var differences = JsonParity.Compare(express.Body, dotnet.Body, ignoredKeys: CreatedKeys);
            Assert.True(differences.Count == 0, string.Join(Environment.NewLine, differences.Take(20)));
        }
        finally
        {
            foreach (var id in made)
            {
                await DeleteAsync(id);
            }
        }
    }

    [Fact]
    public async Task Status_changes_and_extensions_match_and_are_audited_alike()
    {
        var staff = await AdminParity.TokenForRoleAsync("staff");
        var id = await InsertBookingAsync();
        try
        {
            await AdminParity.AssertSameAsync(HttpMethod.Put, $"{Reservations}/{id}/status", """{"status":"lost"}""", staff);
            await AdminParity.AssertSameAsync(HttpMethod.Put, $"{Reservations}/{Guid.NewGuid()}/status", """{"status":"active"}""", staff);
            await AdminParity.AssertSameAsync(HttpMethod.Put, $"{Reservations}/{id}/status", """{"status":"confirmed","admin_notes":"Parity note"}""", staff,
                afterExpress: () => ResetAsync(id, "pending"), ignored: UpdatedKeys);

            foreach (var body in new[] { """{"extra_days":0}""", """{"extra_days":"many"}""", """{"extra_days":2.5}""", "{}" })
            {
                await AdminParity.AssertSameAsync(HttpMethod.Put, $"{Reservations}/{id}/extend", body, staff);
            }

            await AdminParity.AssertSameAsync(HttpMethod.Put, $"{Reservations}/{Guid.NewGuid()}/extend", """{"extra_days":1}""", staff);
            await AdminParity.AssertSameAsync(HttpMethod.Put, $"{Reservations}/{id}/extend", """{"extra_days":"3"}""", staff,
                afterExpress: () => ResetAsync(id, "confirmed"), ignored: UpdatedKeys);

            await SetStatusAsync(id, "completed");
            await AdminParity.AssertSameAsync(HttpMethod.Put, $"{Reservations}/{id}/extend", """{"extra_days":1}""", staff);

            AdminParity.AssertAuditPairsMatch(await AdminParity.AuditRowsAsync(id), expectedPairs: 2);
        }
        finally
        {
            await DeleteAsync(id);
        }
    }

    [Fact]
    public async Task Invoices_are_sent_alike()
    {
        var staff = await AdminParity.TokenForRoleAsync("staff");
        await AdminParity.AssertSameAsync(HttpMethod.Get, $"{Reservations}/{Guid.NewGuid()}/invoice", null, staff);

        // pdfkit compresses its drawing and .NET does not, so the files differ; the headers must not.
        var id = await InsertBookingAsync();
        try
        {
            var express = await InvoiceAsync(ParityEnvironment.ExpressUrl!, id, staff);
            var dotnet = await InvoiceAsync(ParityEnvironment.DotnetUrl!, id, staff);
            Assert.Equal(express, dotnet);
            Assert.Equal((200, "application/pdf", $"inline; filename=invoice-DRC-PARITY-{id[..8]}.pdf", "%PDF-"), express);
        }
        finally
        {
            await DeleteAsync(id);
        }
    }

    private static async Task<(int Status, string? ContentType, string? Disposition, string Start)> InvoiceAsync(Uri baseUrl, string id, string token)
    {
        using var http = new HttpClient(new HttpClientHandler { UseCookies = false });
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(baseUrl, $"{Reservations}/{id}/invoice"));
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        using var response = await http.SendAsync(request, TestContext.Current.CancellationToken);
        var bytes = await response.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);
        return ((int)response.StatusCode, response.Content.Headers.ContentType?.MediaType,
            response.Content.Headers.ContentDisposition?.ToString(), System.Text.Encoding.ASCII.GetString(bytes, 0, Math.Min(5, bytes.Length)));
    }

    private static async Task<string> FirstCarAsync()
    {
        await using var db = await ParityEnvironment.OpenDatabaseAsync();
        return await db.QueryFirstAsync<string>("SELECT id FROM cars WHERE is_available = true ORDER BY slug");
    }

    private static async Task<(string CarId, string LocationId, string ExtraId)> LookupAsync()
    {
        ParityEnvironment.SkipUnlessWritesConfigured();
        await using var db = await ParityEnvironment.OpenDatabaseAsync();
        return (
            await db.QueryFirstAsync<string>("SELECT id FROM cars WHERE is_available = true ORDER BY slug"),
            await db.QueryFirstAsync<string>("SELECT id FROM locations WHERE is_active = true ORDER BY name"),
            await db.QueryFirstAsync<string>("SELECT id FROM extras WHERE is_active = true ORDER BY name"));
    }

    /// <summary>A pending guest booking of three days with one extra line, so an extension reprices both.</summary>
    private static async Task<string> InsertBookingAsync()
    {
        var (carId, _, extraId) = await LookupAsync();
        var id = Guid.NewGuid().ToString();
        await using var db = await ParityEnvironment.OpenDatabaseAsync();
        await db.ExecuteAsync(
            """
            INSERT INTO reservations (id, reservation_no, car_id, pickup_date, dropoff_date, status, total_days, daily_rate, extras_total, discount, total_price, guest_name, guest_phone)
            VALUES (@id, @number, @carId, '2034-03-10 10:00:00', '2034-03-13 10:00:00', 'pending', 3, 30.00, 10.00, 5.00, 95.00, 'Parity Guest', @Phone);
            INSERT INTO reservation_extras (id, reservation_id, extra_id, quantity, price) VALUES (@lineId, @id, @extraId, 1, 10.00);
            """,
            new { id, number = $"DRC-PARITY-{id[..8]}", carId, Phone, lineId = Guid.NewGuid().ToString(), extraId });
        return id;
    }

    /// <summary>Undoes what Express changed, so .NET makes the same change from the same row.</summary>
    private static async Task ResetAsync(string id, string status)
    {
        await using var db = await ParityEnvironment.OpenDatabaseAsync();
        await db.ExecuteAsync(
            """
            UPDATE reservations SET status = @status, admin_notes = IF(@status = 'pending', NULL, admin_notes), dropoff_date = '2034-03-13 10:00:00', total_days = 3, extras_total = 10.00, total_price = 95.00
            WHERE id = @id;
            UPDATE reservation_extras SET price = 10.00 WHERE reservation_id = @id;
            """,
            new { id, status });
    }

    private static async Task SetStatusAsync(string id, string status)
    {
        await using var db = await ParityEnvironment.OpenDatabaseAsync();
        await db.ExecuteAsync("UPDATE reservations SET status = @status WHERE id = @id", new { id, status });
    }

    private static async Task DeleteAsync(string id)
    {
        await using var db = await ParityEnvironment.OpenDatabaseAsync();
        await db.ExecuteAsync(
            """
            DELETE FROM notification_log WHERE reservation_id = @id;
            DELETE FROM reservation_extras WHERE reservation_id = @id;
            DELETE FROM reservations WHERE id = @id;
            DELETE FROM admin_audit_log WHERE target_id = @id;
            """,
            new { id });
    }
}
