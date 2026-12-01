using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Dapper;
using MySqlConnector;

namespace NexoraRent.IntegrationTests;

/// <summary>
/// Rows of another tenant are invisible to the storefront and to the initial tenant's staff, and
/// cannot be referenced by their writes (docs/adr/0002-pool-tenancy.md, layer 2). Each test makes
/// a second tenant with a car of its own, removed again at the end.
/// </summary>
public class TenantIsolationApiTests(ApiFixture api)
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_storefront_does_not_show_another_tenants_car()
    {
        await using var other = await OtherTenant.CreateAsync(api);
        using var client = api.CreateClient();

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/cars/{other.CarSlug}", Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await client.GetAsync($"/api/v1/cars/{other.CarId}/availability?pickup_date=2031-01-01T10:00:00&dropoff_date=2031-01-03T10:00:00", Cancel)).StatusCode);

        var list = JsonDocument.Parse(await client.GetStringAsync($"/api/v1/cars?search={other.CarModel}", Cancel)).RootElement;
        Assert.Equal(0, list.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task A_booking_cannot_take_another_tenants_car()
    {
        await using var other = await OtherTenant.CreateAsync(api);
        using var client = api.CreateClient();

        var response = await client.PostAsync("/api/v1/reservations", Json($$"""
            {"car_id":"{{other.CarId}}","pickup_location":"{{TestData.DrenasId}}","dropoff_location":"{{TestData.DrenasId}}",
             "pickup_date":"2031-02-01T10:00:00","dropoff_date":"2031-02-03T10:00:00",
             "guest_name":"Isolation","guest_email":"isolation@example.test","guest_phone":"+38344111222"}
            """), Cancel);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("Car not found", await ErrorAsync(response));
    }

    [Fact]
    public async Task Staff_cannot_read_or_change_another_tenants_car()
    {
        await using var other = await OtherTenant.CreateAsync(api);

        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Get, $"/api/v1/admin/cars/{other.CarId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Put, $"/api/v1/admin/cars/{other.CarId}", """{"color":"Red"}""")).StatusCode);

        await using var db = await api.OpenDatabaseAsync();
        Assert.Equal("White", await db.ExecuteScalarAsync<string>("SELECT color FROM cars WHERE id = @id", new { id = other.CarId }));
    }

    [Fact]
    public async Task Staff_writes_cannot_reference_another_tenants_car()
    {
        await using var other = await OtherTenant.CreateAsync(api);

        var expense = await SendAsync(HttpMethod.Post, "/api/v1/admin/expenses",
            $$"""{"car_id":"{{other.CarId}}","category":"fuel","amount":5,"expense_date":"2031-01-01"}""");
        Assert.Equal("Car not found", await ErrorAsync(expense));

        var rule = await SendAsync(HttpMethod.Post, "/api/v1/admin/pricing/rules",
            $$"""{"name":"Isolation","type":"demand","multiplier":1.5,"conditions":{},"car_id":"{{other.CarId}}"}""");
        Assert.Equal("Car not found", await ErrorAsync(rule));

        await using var db = await api.OpenDatabaseAsync();
        Assert.Equal(0, await db.ExecuteScalarAsync<int>(
            "SELECT (SELECT COUNT(*) FROM car_expenses WHERE car_id = @id) + (SELECT COUNT(*) FROM pricing_rules WHERE car_id = @id)",
            new { id = other.CarId }));
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? json = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", TestData.AccessToken(TestData.OwnerId));
        if (json is not null)
        {
            request.Content = Json(json);
        }

        return await api.CreateClient().SendAsync(request, Cancel);
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    private static async Task<string?> ErrorAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync(Cancel)).RootElement.GetProperty("error").GetString();

    /// <summary>A second tenant with one available car; deleted with everything that points at it.</summary>
    private sealed class OtherTenant : IAsyncDisposable
    {
        private readonly MySqlConnection db;

        private OtherTenant(MySqlConnection db, string tenantId, string carId)
        {
            this.db = db;
            TenantId = tenantId;
            CarId = carId;
        }

        public string TenantId { get; }
        public string CarId { get; }
        public string CarSlug => $"isolation-{CarId[..8]}";
        public string CarModel => $"Isolated{CarId[..8]}";

        public static async Task<OtherTenant> CreateAsync(ApiFixture api)
        {
            var db = await api.OpenDatabaseAsync();
            var tenantId = Guid.NewGuid().ToString();
            var carId = Guid.NewGuid().ToString();

            // Created "later" than the initial tenant, so it is never taken for the first tenant.
            await db.ExecuteAsync("""
                INSERT INTO tenants (id, slug, name, status, created_at)
                VALUES (@tenantId, @slug, 'Isolated company', 'active', CURRENT_TIMESTAMP + INTERVAL 1 DAY);
                INSERT INTO cars (id, tenant_id, brand, model, year, slug, category, fuel, transmission, price_per_day, color, is_available)
                VALUES (@carId, @tenantId, 'Isolation', @model, 2024, @carSlug, 'economy', 'petrol', 'manual', 30.00, 'White', true);
                """,
                new { tenantId, slug = $"isolated-{tenantId[..8]}", carId, model = $"Isolated{carId[..8]}", carSlug = $"isolation-{carId[..8]}" });
            return new OtherTenant(db, tenantId, carId);
        }

        public async ValueTask DisposeAsync()
        {
            await db.ExecuteAsync("""
                DELETE FROM car_expenses WHERE car_id = @CarId;
                DELETE FROM pricing_rules WHERE car_id = @CarId;
                DELETE FROM reservations WHERE car_id = @CarId;
                DELETE FROM cars WHERE id = @CarId;
                DELETE FROM tenants WHERE id = @TenantId;
                """, new { CarId, TenantId });
            await db.DisposeAsync();
        }
    }
}
