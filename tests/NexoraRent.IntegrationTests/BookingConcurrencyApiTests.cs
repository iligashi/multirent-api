using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using NexoraRent.Api.Auth;
using NexoraRent.Core.Reservations;

namespace NexoraRent.IntegrationTests;

/// <summary>
/// ADR 13: one booking per car and time whatever arrives at once, retries that return the booking
/// they made, pending holds that run out and the company's turnaround time. Each test has a company
/// of its own (<see cref="TenantWorld"/>), so its settings and bookings touch no other test.
/// </summary>
public class BookingConcurrencyApiTests(ApiFixture api)
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Storefront_and_staff_bookings_at_once_make_exactly_one()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        var ids = world.Ids;

        var storefront = Enumerable.Range(0, 10).Select(_ =>
            StoreAsync(ids, Guest(ids, "2033-02-01T10:00:00", "2033-02-04T10:00:00")));
        var staff = Enumerable.Range(0, 4).Select(_ =>
            StaffAsync(ids, Staffed(ids, "2033-02-02T10:00:00", "2033-02-03T10:00:00")));
        var results = await Task.WhenAll(storefront.Concat(staff));

        Assert.Single(results, result => result.Status == HttpStatusCode.Created);
        Assert.All(results.Where(result => result.Status != HttpStatusCode.Created), result => Assert.Equal(HttpStatusCode.Conflict, result.Status));
        Assert.Equal(1, await CountAsync(ids, "2033-02-01"));
    }

    [Fact]
    public async Task A_retried_booking_returns_the_booking_it_made()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        var ids = world.Ids;
        var key = Guid.NewGuid().ToString();
        var booking = Guest(ids, "2033-03-01T10:00:00", "2033-03-03T10:00:00");

        var first = await StoreAsync(ids, booking, key);
        var retries = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => StoreAsync(ids, booking, key)));

        Assert.Equal(HttpStatusCode.Created, first.Status);
        Assert.Null(first.Replayed);
        var id = first.Body.GetProperty("reservation").GetProperty("id").GetString();
        Assert.All(retries, retry =>
        {
            Assert.Equal(HttpStatusCode.Created, retry.Status);
            Assert.Equal("true", retry.Replayed);
            Assert.Equal(id, retry.Body.GetProperty("reservation").GetProperty("id").GetString());
        });
        Assert.Equal(1, await CountAsync(ids, "2033-03-01"));
    }

    [Fact]
    public async Task Staff_retries_are_idempotent_too()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        var ids = world.Ids;
        var key = Guid.NewGuid().ToString();
        var booking = Staffed(ids, "2033-03-10T10:00:00", "2033-03-12T10:00:00");

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => StaffAsync(ids, booking, key)));

        Assert.All(results, result => Assert.Equal(HttpStatusCode.Created, result.Status));
        Assert.Single(results.Select(result => result.Body.GetProperty("reservation").GetProperty("id").GetString()).Distinct());
        Assert.Equal(1, await CountAsync(ids, "2033-03-10"));
    }

    [Fact]
    public async Task A_key_cannot_be_reused_for_another_booking_or_by_someone_else()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        var ids = world.Ids;
        var key = Guid.NewGuid().ToString();
        Assert.Equal(HttpStatusCode.Created, (await StoreAsync(ids, Guest(ids, "2033-04-01T10:00:00", "2033-04-02T10:00:00"), key)).Status);

        var otherDates = await StoreAsync(ids, Guest(ids, "2033-04-05T10:00:00", "2033-04-06T10:00:00"), key);
        var otherSender = await StoreAsync(ids, Guest(ids, "2033-04-01T10:00:00", "2033-04-02T10:00:00"), key, customer: true);

        foreach (var refused in new[] { otherDates, otherSender })
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.Status);
            Assert.Equal(IdempotencyKeys.ReusedCode, refused.Body.GetProperty("code").GetString());
            Assert.False(refused.Body.TryGetProperty("reservation", out _));
        }

        Assert.Equal(0, await CountAsync(ids, "2033-04-05"));
    }

    [Theory]
    [InlineData("short")]
    [InlineData("has spaces in it")]
    public async Task A_malformed_key_is_refused(string key)
    {
        await using var world = await TenantWorld.CreateAsync(api);

        var (status, body, _) = await StoreAsync(world.Ids, Guest(world.Ids, "2033-04-10T10:00:00", "2033-04-11T10:00:00"), key);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal(IdempotencyKeys.InvalidMessage, body.GetProperty("error").GetString());
    }

    [Fact]
    public async Task A_pending_booking_stops_holding_the_car_when_its_hold_runs_out_and_then_expires()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        var ids = world.Ids;
        var (_, created, _) = await StoreAsync(ids, Guest(ids, "2033-05-01T10:00:00", "2033-05-03T10:00:00"));
        var pendingId = created.GetProperty("reservation").GetProperty("id").GetString()!;
        Assert.True(await HoldIsInTheFutureAsync(pendingId));

        // While held, the car is taken; once the hold is past, it is free before the job has run.
        Assert.Equal(HttpStatusCode.Conflict, (await StoreAsync(ids, Guest(ids, "2033-05-02T10:00:00", "2033-05-04T10:00:00"))).Status);
        await ExecAsync("UPDATE reservations SET hold_expires_at = UTC_TIMESTAMP() - INTERVAL 1 MINUTE WHERE id = @pendingId", new { pendingId });
        var available = await StoreGetAsync(ids, $"/api/v1/cars/{ids.Car}/availability?pickup_date=2033-05-02T10:00:00&dropoff_date=2033-05-04T10:00:00");
        Assert.True(available.GetProperty("is_available").GetBoolean());
        var (taken, takenBody, _) = await StoreAsync(ids, Guest(ids, "2033-05-02T10:00:00", "2033-05-04T10:00:00"));
        Assert.Equal(HttpStatusCode.Created, taken);

        await using (var scope = api.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IBookingHoldRepository>().SweepAsync(Cancel);
        }

        Assert.Equal("expired", await StatusOfAsync(pendingId));

        // Staff may confirm an expired booking, but not over the booking that took its place.
        var (confirm, confirmBody) = await StaffSendAsync(ids, HttpMethod.Put, $"/api/v1/admin/reservations/{pendingId}/status", new { status = "confirmed" });
        Assert.Equal(HttpStatusCode.Conflict, confirm);
        Assert.Equal("Car is not available for selected dates", confirmBody.GetProperty("error").GetString());

        // Confirming clears a hold; putting a booking back to pending starts a new one.
        var takenId = takenBody.GetProperty("reservation").GetProperty("id").GetString()!;
        Assert.Equal(HttpStatusCode.OK, (await StaffSendAsync(ids, HttpMethod.Put, $"/api/v1/admin/reservations/{takenId}/status", new { status = "confirmed" })).Status);
        Assert.False(await HoldIsInTheFutureAsync(takenId));
        Assert.Equal(HttpStatusCode.OK, (await StaffSendAsync(ids, HttpMethod.Put, $"/api/v1/admin/reservations/{takenId}/status", new { status = "pending" })).Status);
        Assert.True(await HoldIsInTheFutureAsync(takenId));
    }

    [Fact]
    public async Task The_turnaround_keeps_time_free_on_both_sides_of_a_booking()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        var ids = world.Ids;
        var (saved, _) = await StaffSendAsync(ids, HttpMethod.Put, "/api/v1/admin/settings", new { turnaround_minutes = 120 });
        Assert.Equal(HttpStatusCode.OK, saved);
        Assert.Equal(HttpStatusCode.Created, (await StoreAsync(ids, Guest(ids, "2033-06-10T10:00:00", "2033-06-12T10:00:00"))).Status);

        // After: free from 12:00. Before: the next booking must be back by 08:00.
        Assert.Equal(HttpStatusCode.Conflict, (await StoreAsync(ids, Guest(ids, "2033-06-12T11:00:00", "2033-06-13T11:00:00"))).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await StoreAsync(ids, Guest(ids, "2033-06-09T09:00:00", "2033-06-10T09:00:00"))).Status);
        Assert.Equal(HttpStatusCode.Created, (await StoreAsync(ids, Guest(ids, "2033-06-12T12:00:00", "2033-06-13T12:00:00"))).Status);
        Assert.Equal(HttpStatusCode.Created, (await StoreAsync(ids, Guest(ids, "2033-06-09T08:00:00", "2033-06-10T08:00:00"))).Status);

        // The date picker sees the widened time, so it never offers what a booking would refuse.
        var availability = await StoreGetAsync(ids, $"/api/v1/cars/{ids.Car}/availability?pickup_date=2033-06-12T11:00:00&dropoff_date=2033-06-12T11:30:00");
        Assert.False(availability.GetProperty("is_available").GetBoolean());
        Assert.Contains(availability.GetProperty("blocked_dates").EnumerateArray(), period =>
            period.GetProperty("pickup_date").GetString()!.StartsWith("2033-06-10T08:00:00", StringComparison.Ordinal)
            && period.GetProperty("dropoff_date").GetString()!.StartsWith("2033-06-12T12:00:00", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1441)]
    public async Task A_turnaround_out_of_range_is_not_saved(int minutes)
    {
        await using var world = await TenantWorld.CreateAsync(api);

        var (status, body) = await StaffSendAsync(world.Ids, HttpMethod.Put, "/api/v1/admin/settings", new { turnaround_minutes = minutes });

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal(Turnaround.InvalidMessage, body.GetProperty("error").GetString());
    }

    private static Dictionary<string, object> Guest(TenantIds ids, string pickup, string dropoff) => new()
    {
        ["car_id"] = ids.Car,
        ["pickup_location"] = ids.Location,
        ["dropoff_location"] = ids.Location,
        ["pickup_date"] = pickup,
        ["dropoff_date"] = dropoff,
        ["guest_name"] = "Ann Guest",
        ["guest_email"] = "ann@example.test",
        ["guest_phone"] = "+38344111222",
    };

    private static Dictionary<string, object> Staffed(TenantIds ids, string pickup, string dropoff) => new()
    {
        ["car_id"] = ids.Car,
        ["pickup_location"] = ids.Location,
        ["dropoff_location"] = ids.Location,
        ["pickup_date"] = pickup,
        ["dropoff_date"] = dropoff,
        ["customer_name"] = "Desk Booking",
    };

    private async Task<(HttpStatusCode Status, JsonElement Body, string? Replayed)> StoreAsync(
        TenantIds ids, object body, string? key = null, bool customer = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/v1/reservations", UriKind.Relative)) { Content = JsonContent.Create(body) };
        request.Headers.Add(StorefrontEdge.HostHeader, ids.Host);
        request.Headers.Add(StorefrontEdge.KeyHeader, ApiFixture.StorefrontEdgeKey);
        if (key is not null)
        {
            request.Headers.TryAddWithoutValidation(IdempotencyKeys.Header, key);
        }

        if (customer)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", TestData.CustomerToken(ids.Customer, tenantId: ids.Tenant));
        }

        return await ReadAsync(request);
    }

    private async Task<(HttpStatusCode Status, JsonElement Body, string? Replayed)> StaffAsync(TenantIds ids, object body, string? key = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/v1/admin/reservations", UriKind.Relative)) { Content = JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", TestData.AccessToken(ids.Owner));
        if (key is not null)
        {
            request.Headers.TryAddWithoutValidation(IdempotencyKeys.Header, key);
        }

        return await ReadAsync(request);
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> StaffSendAsync(TenantIds ids, HttpMethod method, string path, object body)
    {
        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative)) { Content = JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", TestData.AccessToken(ids.Owner));
        var (status, json, _) = await ReadAsync(request);
        return (status, json);
    }

    private async Task<JsonElement> StoreGetAsync(TenantIds ids, string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(path, UriKind.Relative));
        request.Headers.Add(StorefrontEdge.HostHeader, ids.Host);
        request.Headers.Add(StorefrontEdge.KeyHeader, ApiFixture.StorefrontEdgeKey);
        var (status, body, _) = await ReadAsync(request);
        Assert.Equal(HttpStatusCode.OK, status);
        return body;
    }

    private async Task<(HttpStatusCode Status, JsonElement Body, string? Replayed)> ReadAsync(HttpRequestMessage request)
    {
        using var response = await api.CreateClient().SendAsync(request, Cancel);
        var text = await response.Content.ReadAsStringAsync(Cancel);
        var replayed = response.Headers.TryGetValues(IdempotencyKeys.ReplayedHeader, out var values) ? values.Single() : null;
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone(), replayed);
    }

    private async Task<int> CountAsync(TenantIds ids, string pickupDay)
    {
        await using var db = await api.OpenDatabaseAsync();
        return await db.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM reservations WHERE tenant_id = @Tenant AND car_id = @Car AND DATE(pickup_date) BETWEEN @day AND @day + INTERVAL 1 DAY",
            new { ids.Tenant, ids.Car, day = pickupDay });
    }

    private async Task<string?> StatusOfAsync(string id)
    {
        await using var db = await api.OpenDatabaseAsync();
        return await db.ExecuteScalarAsync<string?>("SELECT status FROM reservations WHERE id = @id", new { id });
    }

    private async Task<bool> HoldIsInTheFutureAsync(string id)
    {
        await using var db = await api.OpenDatabaseAsync();
        return await db.ExecuteScalarAsync<bool>("SELECT COALESCE(hold_expires_at > UTC_TIMESTAMP(), FALSE) FROM reservations WHERE id = @id", new { id });
    }

    private async Task ExecAsync(string sql, object parameters)
    {
        await using var db = await api.OpenDatabaseAsync();
        await db.ExecuteAsync(sql, parameters);
    }
}
