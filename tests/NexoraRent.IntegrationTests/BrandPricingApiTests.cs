using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using NexoraRent.Api.Auth;

namespace NexoraRent.IntegrationTests;

/// <summary>
/// Per-brand car prices (docs/adr/0011-per-brand-pricing.md): one company, two brands on two
/// hosts, the same car at two prices. The price a brand's site shows is the price it charges.
/// </summary>
public class BrandPricingApiTests(ApiFixture api)
{
    private const string V1 = "/api/v1";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Each_brand_shows_and_charges_its_own_price()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        var ids = world.Ids;
        var (premium, premiumHost) = await AddBrandAsync(ids);

        var (status, _) = await StaffAsync(HttpMethod.Put, $"{V1}/admin/pricing/cars/{ids.Car}/brands/{premium}", ids.Owner,
            new { price_per_day = 45.5, price_per_week = 280 });
        Assert.Equal(HttpStatusCode.OK, status);

        // The car page: the premium brand's price there, the car's own price on the first brand.
        var premiumCar = (await StoreAsync(HttpMethod.Get, $"{V1}/cars/{ids.CarSlug}", premiumHost)).Body.GetProperty("car");
        Assert.Equal(45.5m, premiumCar.GetProperty("price_per_day").GetDecimal());
        Assert.Equal(280m, premiumCar.GetProperty("price_per_week").GetDecimal());
        Assert.False(premiumCar.TryGetProperty("brand_price_per_day", out _));
        Assert.False(premiumCar.TryGetProperty("has_brand_price", out _));

        var ownCar = (await StoreAsync(HttpMethod.Get, $"{V1}/cars/{ids.CarSlug}", ids.Host!)).Body.GetProperty("car");
        Assert.Equal(30m, ownCar.GetProperty("price_per_day").GetDecimal());

        // The list, its price filter and the featured cars use the same price.
        Assert.Equal(45.5m, CarIn(await StoreAsync(HttpMethod.Get, $"{V1}/cars?price_min=40&sort=price_desc", premiumHost), ids.Car)!.Value.GetProperty("price_per_day").GetDecimal());
        Assert.Null(CarIn(await StoreAsync(HttpMethod.Get, $"{V1}/cars?price_min=40", ids.Host!), ids.Car));
        Assert.Equal(45.5m, CarIn(await StoreAsync(HttpMethod.Get, $"{V1}/cars/featured", premiumHost), ids.Car)!.Value.GetProperty("price_per_day").GetDecimal());

        // A booking on the premium site is charged its price and records the brand.
        var (booked, body) = await StoreAsync(HttpMethod.Post, $"{V1}/reservations", premiumHost, Booking(ids));
        Assert.Equal(HttpStatusCode.Created, booked);
        var reservation = body.GetProperty("reservation");
        Assert.Equal(45.5m, reservation.GetProperty("daily_rate").GetDecimal());
        Assert.Equal(91m, reservation.GetProperty("total_price").GetDecimal());

        await using var db = await api.OpenDatabaseAsync();
        Assert.Equal(premium, await db.ExecuteScalarAsync<string>(
            "SELECT brand_id FROM reservations WHERE tenant_id = @Tenant AND id = @id",
            new { ids.Tenant, id = reservation.GetProperty("id").GetString() }));

        // The staff preview prices either brand.
        var preview = $"{V1}/admin/pricing/calculate?car_id={ids.Car}&pickup_date=2033-03-01&dropoff_date=2033-03-03";
        Assert.Equal(30m, (await StaffAsync(HttpMethod.Get, preview, ids.Owner)).Body.GetProperty("daily_rate").GetDecimal());
        Assert.Equal(45.5m, (await StaffAsync(HttpMethod.Get, $"{preview}&brand_id={premium}", ids.Owner)).Body.GetProperty("daily_rate").GetDecimal());
    }

    [Fact]
    public async Task Staff_list_set_and_clear_a_brands_price()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        var ids = world.Ids;
        var (premium, premiumHost) = await AddBrandAsync(ids);
        var path = $"{V1}/admin/pricing/cars/{ids.Car}/brands";

        var (status, list) = await StaffAsync(HttpMethod.Get, path, ids.Owner);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(30m, list.GetProperty("car").GetProperty("price_per_day").GetDecimal());
        var brands = list.GetProperty("brands").EnumerateArray().ToList();
        Assert.Equal(2, brands.Count);
        Assert.All(brands, brand => Assert.Equal(JsonValueKind.Null, brand.GetProperty("price_per_day").ValueKind));

        Assert.Equal(HttpStatusCode.OK, (await StaffAsync(HttpMethod.Put, $"{path}/{premium}", ids.Owner, new { price_per_day = 50 })).Status);
        var set = (await StaffAsync(HttpMethod.Get, path, ids.Owner)).Body.GetProperty("brands").EnumerateArray()
            .Single(brand => brand.GetProperty("brand_id").GetString() == premium);
        Assert.Equal(50m, set.GetProperty("price_per_day").GetDecimal());
        Assert.Equal(JsonValueKind.Null, set.GetProperty("price_per_week").ValueKind);

        // No week price on the brand means none on its site, even if the car has one.
        await using (var db = await api.OpenDatabaseAsync())
        {
            await db.ExecuteAsync("UPDATE cars SET price_per_week = 180 WHERE tenant_id = @Tenant AND id = @Car", new { ids.Tenant, ids.Car });
        }

        var car = (await StoreAsync(HttpMethod.Get, $"{V1}/cars/{ids.CarSlug}", premiumHost)).Body.GetProperty("car");
        Assert.Equal(50m, car.GetProperty("price_per_day").GetDecimal());
        Assert.Equal(JsonValueKind.Null, car.GetProperty("price_per_week").ValueKind);

        // Cleared: the car's own prices again; clearing twice is harmless.
        Assert.Equal(HttpStatusCode.OK, (await StaffAsync(HttpMethod.Delete, $"{path}/{premium}", ids.Owner)).Status);
        Assert.Equal(HttpStatusCode.OK, (await StaffAsync(HttpMethod.Delete, $"{path}/{premium}", ids.Owner)).Status);
        car = (await StoreAsync(HttpMethod.Get, $"{V1}/cars/{ids.CarSlug}", premiumHost)).Body.GetProperty("car");
        Assert.Equal(30m, car.GetProperty("price_per_day").GetDecimal());
        Assert.Equal(180m, car.GetProperty("price_per_week").GetDecimal());
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"price_per_day":0}""")]
    [InlineData("""{"price_per_day":-5}""")]
    [InlineData("""{"price_per_day":"abc"}""")]
    [InlineData("""{"price_per_day":100000000}""")]
    [InlineData("""{"price_per_day":40,"price_per_week":0}""")]
    public async Task A_price_must_be_above_zero_and_fit_the_column(string json)
    {
        await using var world = await TenantWorld.CreateAsync(api);
        var ids = world.Ids;

        using var request = new HttpRequestMessage(HttpMethod.Put, $"{V1}/admin/pricing/cars/{ids.Car}/brands/{ids.Brand}")
        {
            Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", TestData.AccessToken(ids.Owner));
        using var response = await api.CreateClient().SendAsync(request, Cancel);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await using var db = await api.OpenDatabaseAsync();
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM brand_car_prices WHERE tenant_id = @Tenant", new { ids.Tenant }));
    }

    [Fact]
    public async Task Without_a_host_the_cars_own_price_applies()
    {
        await using var db = await api.OpenDatabaseAsync();
        var brand = await db.ExecuteScalarAsync<string>(
            "SELECT id FROM brands WHERE tenant_id = @TenantId ORDER BY created_at LIMIT 1", new { TestData.TenantId });
        await db.ExecuteAsync(
            "INSERT INTO brand_car_prices (tenant_id, brand_id, car_id, price_per_day) VALUES (@TenantId, @brand, @GolfId, 999)",
            new { TestData.TenantId, brand, TestData.GolfId });
        try
        {
            using var response = await api.CreateClient().GetAsync(new Uri($"{V1}/cars/volkswagen-golf-8", UriKind.Relative), Cancel);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var golf = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Cancel)).RootElement.GetProperty("car");
            Assert.NotEqual(999m, golf.GetProperty("price_per_day").GetDecimal());
        }
        finally
        {
            await db.ExecuteAsync("DELETE FROM brand_car_prices WHERE tenant_id = @TenantId AND car_id = @GolfId", new { TestData.TenantId, TestData.GolfId });
        }
    }

    /// <summary>A second brand of the world's company with a verified host of its own.</summary>
    private async Task<(string Brand, string Host)> AddBrandAsync(TenantIds ids)
    {
        var brand = Guid.NewGuid().ToString();
        var host = $"premium-{Guid.NewGuid().ToString("N")[..12]}.example.test";
        await using var db = await api.OpenDatabaseAsync();
        await db.ExecuteAsync("""
            INSERT INTO brands (id, tenant_id, legal_entity_id, slug, name)
              SELECT @newBrand, tenant_id, legal_entity_id, @slug, @name FROM brands WHERE tenant_id = @Tenant AND id = @Brand;
            INSERT INTO tenant_domains (id, tenant_id, brand_id, host, kind, verified_at)
              VALUES (UUID(), @Tenant, @newBrand, @host, 'custom', CURRENT_TIMESTAMP);
            """,
            // MySqlConnector matches parameter names case-insensitively: "brand" would clash with "Brand".
            new { newBrand = brand, ids.Tenant, ids.Brand, host, slug = $"premium-{brand[..8]}", name = $"{ids.Marker} Premium" });
        return (brand, host);
    }

    private static Dictionary<string, object> Booking(TenantIds ids) => new()
    {
        ["car_id"] = ids.Car,
        ["pickup_location"] = ids.Location,
        ["dropoff_location"] = ids.Location,
        ["pickup_date"] = "2033-04-01T10:00:00",
        ["dropoff_date"] = "2033-04-03T10:00:00",
        ["guest_name"] = "Brand Guest",
        ["guest_email"] = "brand-guest@example.test",
        ["guest_phone"] = "+38344111222",
    };

    private static JsonElement? CarIn((HttpStatusCode Status, JsonElement Body) response, string carId)
    {
        Assert.Equal(HttpStatusCode.OK, response.Status);
        foreach (var car in response.Body.GetProperty("cars").EnumerateArray())
        {
            if (car.GetProperty("id").GetString() == carId)
            {
                return car;
            }
        }

        return null;
    }

    private Task<(HttpStatusCode Status, JsonElement Body)> StaffAsync(HttpMethod method, string path, string userId, object? body = null) =>
        SendAsync(method, path, body, request =>
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", TestData.AccessToken(userId)));

    private Task<(HttpStatusCode Status, JsonElement Body)> StoreAsync(HttpMethod method, string path, string host, object? body = null) =>
        SendAsync(method, path, body, request =>
        {
            request.Headers.Add(StorefrontEdge.HostHeader, host);
            request.Headers.Add(StorefrontEdge.KeyHeader, ApiFixture.StorefrontEdgeKey);
        });

    private async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(HttpMethod method, string path, object? body, Action<HttpRequestMessage> prepare)
    {
        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        prepare(request);
        using var response = await api.CreateClient().SendAsync(request, Cancel);
        var text = await response.Content.ReadAsStringAsync(Cancel);
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }
}
