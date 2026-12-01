using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Dapper;

namespace NexoraRent.IntegrationTests;

/// <summary>
/// <c>/admin/deliveries</c>. Deliveries made here are for the completed, unreviewed booking and
/// driven by the staff user; tests that read lists only look for their own rows.
/// </summary>
public class AdminDeliveryApiTests(ApiFixture api)
{
    private const string Deliveries = "/api/v1/admin/deliveries";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private HttpClient Client => api.CreateClient();

    private static string Staff => TestData.AccessToken(TestData.StaffId);

    private static string Customer => TestData.CustomerToken(TestData.CustomerId);

    [Fact]
    public async Task Staff_can_use_every_route_and_customers_none()
    {
        var id = await CreateAsync();

        foreach (var (method, path, body) in new[]
        {
            (HttpMethod.Get, Deliveries, (string?)null),
            (HttpMethod.Get, $"{Deliveries}/drivers", null),
            (HttpMethod.Post, $"{Deliveries}/{id}/location", """{"lat":42,"lng":21}"""),
            (HttpMethod.Put, $"{Deliveries}/{id}/status", """{"status":"arrived"}"""),
        })
        {
            var refused = await SendAsync(method, path, Customer, body);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(method, path, Staff, body)).StatusCode);
        }
    }

    [Fact]
    public async Task A_delivery_is_assigned_to_a_staff_driver_only()
    {
        var created = await SendAsync(HttpMethod.Post, Deliveries, Staff,
            $$"""{"reservation_id":"{{TestData.CompletedUnreviewedId}}","driver_id":"{{TestData.StaffId}}","type":"delivery","destination_lat":42.66,"destination_lng":"21.16","notes":"Gate 2"}""");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var delivery = (await ReadAsync(created)).GetProperty("delivery");
        Assert.Equal("assigned", delivery.GetProperty("status").GetString());
        Assert.Equal(42.66m, delivery.GetProperty("destination_lat").GetDecimal());
        Assert.False(string.IsNullOrWhiteSpace(delivery.GetProperty("driver_name").GetString()));

        foreach (var (body, message) in new[]
        {
            ($$"""{"reservation_id":"{{TestData.CompletedUnreviewedId}}","driver_id":"{{TestData.CustomerId}}","type":"delivery"}""", "Driver not found"),
            ($$"""{"reservation_id":"{{TestData.CompletedUnreviewedId}}","driver_id":"{{Guid.NewGuid()}}","type":"delivery"}""", "Driver not found"),
            ($$"""{"reservation_id":"{{Guid.NewGuid()}}","driver_id":"{{TestData.StaffId}}","type":"delivery"}""", "Reservation not found"),
            ($$"""{"reservation_id":"{{TestData.CompletedUnreviewedId}}","driver_id":"{{TestData.StaffId}}","type":"courier"}""", "type must be one of: delivery, return_pickup"),
        })
        {
            var refused = await SendAsync(HttpMethod.Post, Deliveries, Staff, body);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Equal(message, await ErrorAsync(refused));
        }
    }

    [Fact]
    public async Task Status_changes_stamp_the_start_and_the_end()
    {
        var id = await CreateAsync();

        var enRoute = (await ReadAsync(await SendAsync(HttpMethod.Put, $"{Deliveries}/{id}/status", Staff, """{"status":"en_route"}"""))).GetProperty("delivery");
        Assert.NotEqual(JsonValueKind.Null, enRoute.GetProperty("started_at").ValueKind);
        Assert.Equal(JsonValueKind.Null, enRoute.GetProperty("completed_at").ValueKind);
        Assert.True(enRoute.TryGetProperty("driver_phone", out _));

        var completed = (await ReadAsync(await SendAsync(HttpMethod.Put, $"{Deliveries}/{id}/status", Staff, """{"status":"completed"}"""))).GetProperty("delivery");
        Assert.Equal("completed", completed.GetProperty("status").GetString());
        Assert.NotEqual(JsonValueKind.Null, completed.GetProperty("completed_at").ValueKind);

        var invalid = await SendAsync(HttpMethod.Put, $"{Deliveries}/{Guid.NewGuid()}/status", Staff, """{"status":"lost"}""");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal("Invalid status", await ErrorAsync(invalid));

        var missing = await SendAsync(HttpMethod.Put, $"{Deliveries}/{Guid.NewGuid()}/status", Staff, """{"status":"arrived"}""");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("Delivery not found", await ErrorAsync(missing));
    }

    [Fact]
    public async Task Positions_are_filed_under_the_driver_and_listed_newest_first()
    {
        var id = await CreateAsync();
        Assert.Equal(JsonValueKind.Null, (await ReadAsync(await SendAsync(HttpMethod.Get, $"{Deliveries}/{id}/location/latest", Staff))).GetProperty("location").ValueKind);

        await AddLocationAsync(id, 42.1m, "2020-01-01 08:00:00");
        await AddLocationAsync(id, 42.2m, "2020-01-01 08:01:00");
        var posted = await SendAsync(HttpMethod.Post, $"{Deliveries}/{id}/location", Staff, """{"lat":"42.3","lng":21.3,"speed":50}""");
        Assert.True((await ReadAsync(posted)).GetProperty("success").GetBoolean());

        var locations = (await ReadAsync(await SendAsync(HttpMethod.Get, $"{Deliveries}/{id}/locations", Staff))).GetProperty("locations");
        Assert.Equal([42.3m, 42.2m, 42.1m], locations.EnumerateArray().Select(l => l.GetProperty("lat").GetDecimal()));
        var latest = (await ReadAsync(await SendAsync(HttpMethod.Get, $"{Deliveries}/{id}/location/latest", Staff))).GetProperty("location");
        Assert.Equal(50m, latest.GetProperty("speed").GetDecimal());

        await using var db = await api.OpenDatabaseAsync();
        Assert.Equal(TestData.StaffId, await db.QuerySingleAsync<string>(
            "SELECT driver_id FROM driver_locations WHERE assignment_id = @id AND lat = 42.3", new { id }));

        var missing = await SendAsync(HttpMethod.Post, $"{Deliveries}/{Guid.NewGuid()}/location", Staff, """{"lat":42,"lng":21}""");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        var noCoordinates = await SendAsync(HttpMethod.Post, $"{Deliveries}/{id}/location", Staff, """{"lat":0,"lng":21}""");
        Assert.Equal("lat and lng required", await ErrorAsync(noCoordinates));
    }

    [Fact]
    public async Task The_list_filters_by_status_and_shows_the_booking()
    {
        var id = await CreateAsync();
        await SendAsync(HttpMethod.Put, $"{Deliveries}/{id}/status", Staff, """{"status":"cancelled"}""");

        var body = await ReadAsync(await SendAsync(HttpMethod.Get, $"{Deliveries}?status=cancelled&limit=100", Staff));
        var mine = body.GetProperty("deliveries").EnumerateArray().Single(d => d.GetProperty("id").GetString() == id);
        Assert.All(body.GetProperty("deliveries").EnumerateArray(), d => Assert.Equal("cancelled", d.GetProperty("status").GetString()));
        Assert.False(string.IsNullOrEmpty(mine.GetProperty("reservation_no").GetString()));
        Assert.False(string.IsNullOrEmpty(mine.GetProperty("car_name").GetString()));
        Assert.True(body.GetProperty("total").GetInt32() >= 1);

        var drivers = (await ReadAsync(await SendAsync(HttpMethod.Get, $"{Deliveries}/drivers", Staff))).GetProperty("drivers").EnumerateArray()
            .Select(d => d.GetProperty("id").GetString()).ToList();
        Assert.Contains(TestData.StaffId, drivers);
        Assert.DoesNotContain(TestData.CustomerId, drivers);
    }

    [Fact]
    public async Task Only_confirmed_and_active_bookings_are_offered_with_their_return_date()
    {
        var reservations = (await ReadAsync(await SendAsync(HttpMethod.Get, $"{Deliveries}/reservations", Staff))).GetProperty("reservations").EnumerateArray().ToList();

        // DRC-1 is a seeded confirmed booking that no test changes; the completed one must not be offered.
        var confirmed = reservations.Single(r => r.GetProperty("reservation_no").GetString() == "DRC-1");
        Assert.Equal(new DateTime(2026, 12, 15, 10, 0, 0), confirmed.GetProperty("return_date").GetDateTime());
        Assert.Equal("Volkswagen Golf 8", confirmed.GetProperty("car_name").GetString());
        Assert.DoesNotContain(TestData.CompletedUnreviewedId, reservations.Select(r => r.GetProperty("id").GetString()));
    }

    private async Task<string> CreateAsync()
    {
        var id = Guid.NewGuid().ToString();
        await using var db = await api.OpenDatabaseAsync();
        await db.ExecuteAsync(
            "INSERT INTO delivery_assignments (id, tenant_id, reservation_id, driver_id, type) VALUES (@id, (SELECT id FROM tenants ORDER BY created_at, id LIMIT 1), @reservation, @driver, 'delivery')",
            new { id, reservation = TestData.CompletedUnreviewedId, driver = TestData.StaffId });
        return id;
    }

    private async Task AddLocationAsync(string assignmentId, decimal lat, string recordedAt)
    {
        await using var db = await api.OpenDatabaseAsync();
        await db.ExecuteAsync(
            "INSERT INTO driver_locations (id, tenant_id, driver_id, assignment_id, lat, lng, recorded_at) VALUES (UUID(), (SELECT id FROM tenants ORDER BY created_at, id LIMIT 1), @driver, @assignmentId, @lat, 21, @recordedAt)",
            new { driver = TestData.StaffId, assignmentId, lat, recordedAt });
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? token, string? json = null)
    {
        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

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
