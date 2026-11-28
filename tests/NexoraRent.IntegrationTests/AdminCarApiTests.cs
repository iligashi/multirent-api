using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Dapper;

namespace NexoraRent.IntegrationTests;

/// <summary>
/// <c>/admin/cars</c>. Each test adds its own "Testmobil" cars and takes them off the public list
/// again in a <c>finally</c>; the seeded cars are only read.
/// </summary>
[Collection(FleetTests.Name)]
public class AdminCarApiTests(ApiFixture api)
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private HttpClient Client => api.CreateClient();

    private static string Owner => TestData.AccessToken(TestData.OwnerId);

    private static string Staff => TestData.AccessToken(TestData.StaffId);

    [Fact]
    public async Task Staff_can_read_a_car_with_its_plate_vin_and_images_but_not_write()
    {
        var response = await SendAsync(HttpMethod.Get, $"/api/v1/admin/cars/{TestData.GolfId}", Staff);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var car = (await ReadAsync(response)).GetProperty("car");
        Assert.Equal("01-111-AA", car.GetProperty("license_plate").GetString());
        Assert.True(car.TryGetProperty("vin", out _));
        Assert.Equal(["Bluetooth", "Air conditioning"], car.GetProperty("features").EnumerateArray().Select(f => f.GetString()));
        Assert.Equal(["Golf front", "Golf side"], car.GetProperty("images").EnumerateArray().Select(i => i.GetProperty("alt_text").GetString()));

        var missing = await SendAsync(HttpMethod.Get, $"/api/v1/admin/cars/{Guid.NewGuid()}", Staff);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("Car not found", await ErrorAsync(missing));

        foreach (var (method, path) in new[]
        {
            (HttpMethod.Post, "/api/v1/admin/cars"),
            (HttpMethod.Put, $"/api/v1/admin/cars/{TestData.GolfId}"),
            (HttpMethod.Delete, $"/api/v1/admin/cars/{TestData.GolfId}"),
            (HttpMethod.Patch, $"/api/v1/admin/cars/{TestData.GolfId}/toggle"),
            (HttpMethod.Post, $"/api/v1/admin/cars/{TestData.GolfId}/images/url"),
            (HttpMethod.Delete, $"/api/v1/admin/cars/{TestData.GolfId}/images/bbbbbbbb-0000-4000-8000-000000000001"),
        })
        {
            var forbidden = await SendAsync(method, path, Staff, "{}");
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
            Assert.Equal("Manager access required", await ErrorAsync(forbidden));
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Get, $"/api/v1/admin/cars/{TestData.GolfId}", null)).StatusCode);
    }

    [Fact]
    public async Task A_car_is_created_changed_toggled_and_deactivated()
    {
        var plate = Plate();
        var created = await SendAsync(HttpMethod.Post, "/api/v1/admin/cars", Owner, $$"""
            {"brand":"Testmobil","model":"Create {{plate}}","year":2025,"category":"van","fuel":"electric","transmission":"automatic",
             "seats":"","horsepower":"","color":"","license_plate":"{{plate}}","price_per_day":"60.5","features":["Heated seats"],"is_featured":false}
            """);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var car = (await ReadAsync(created)).GetProperty("car");
        var id = car.GetProperty("id").GetString()!;
        try
        {
            Assert.Equal($"testmobil-create-{plate.ToLowerInvariant()}-2025", car.GetProperty("slug").GetString());
            Assert.Equal((5, 4, 0), (car.GetProperty("seats").GetInt32(), car.GetProperty("doors").GetInt32(), car.GetProperty("mileage").GetInt32()));
            Assert.Equal(JsonValueKind.Null, car.GetProperty("horsepower").ValueKind);
            Assert.Equal(60.50m, car.GetProperty("price_per_day").GetDecimal());
            Assert.True(car.GetProperty("is_available").GetBoolean());
            Assert.Equal(["Heated seats"], car.GetProperty("features").EnumerateArray().Select(f => f.GetString()));

            // The admin form sends license_plate: "" on every save; that keeps the plate.
            var changed = await SendAsync(HttpMethod.Put, $"/api/v1/admin/cars/{id}", Owner,
                """{"model":"Renamed","license_plate":"","color":null,"mileage":"1200","features":[],"vin":"SHOULD-NOT-SET"}""");
            Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
            var after = (await ReadAsync(changed)).GetProperty("car");
            Assert.Equal(("Renamed", plate, 1200), (after.GetProperty("model").GetString(), after.GetProperty("license_plate").GetString(), after.GetProperty("mileage").GetInt32()));
            Assert.Equal(JsonValueKind.Null, after.GetProperty("vin").ValueKind);
            Assert.Equal(0, after.GetProperty("features").GetArrayLength());
            Assert.Equal(car.GetProperty("slug").GetString(), after.GetProperty("slug").GetString());

            var toggled = (await ReadAsync(await SendAsync(HttpMethod.Patch, $"/api/v1/admin/cars/{id}/toggle", Owner))).GetProperty("car");
            Assert.Equal(id, toggled.GetProperty("id").GetString());
            Assert.False(toggled.GetProperty("is_available").GetBoolean());
            Assert.True((await ReadAsync(await SendAsync(HttpMethod.Patch, $"/api/v1/admin/cars/{id}/toggle", Owner))).GetProperty("car").GetProperty("is_available").GetBoolean());

            var deactivated = await SendAsync(HttpMethod.Delete, $"/api/v1/admin/cars/{id}", Owner);
            Assert.Equal(HttpStatusCode.OK, deactivated.StatusCode);
            Assert.Equal("Car deactivated", (await ReadAsync(deactivated)).GetProperty("message").GetString());

            await using var db = await api.OpenDatabaseAsync();
            Assert.False(await db.ExecuteScalarAsync<bool>("SELECT is_available FROM cars WHERE id = @id", new { id }));
            Assert.Equal(1, await db.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM admin_audit_log WHERE target_id = @id AND method = 'PUT' AND action LIKE '%/admin/cars/:id' AND status_code = 200", new { id }));
        }
        finally
        {
            await HideAsync(id);
        }
    }

    [Fact]
    public async Task Bad_bodies_are_400s_missing_cars_404s_and_duplicates_409s()
    {
        var bad = await SendAsync(HttpMethod.Post, "/api/v1/admin/cars", Owner, """{"brand":"Testmobil","model":"Bad","year":2025,"category":"truck"}""");
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.StartsWith("category must be one of", await ErrorAsync(bad), StringComparison.Ordinal);

        // Express answers a missing car before it would look at the body.
        var missing = await SendAsync(HttpMethod.Put, $"/api/v1/admin/cars/{Guid.NewGuid()}", Owner, """{"year":"soon"}""");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        foreach (var (method, path) in new[]
        {
            (HttpMethod.Put, $"/api/v1/admin/cars/{Guid.NewGuid()}"),
            (HttpMethod.Delete, $"/api/v1/admin/cars/{Guid.NewGuid()}"),
            (HttpMethod.Patch, $"/api/v1/admin/cars/{Guid.NewGuid()}/toggle"),
        })
        {
            var response = await SendAsync(method, path, Owner, "{}");
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal("Car not found", await ErrorAsync(response));
        }

        var invalidChange = await SendAsync(HttpMethod.Put, $"/api/v1/admin/cars/{TestData.FiatId}", Owner, """{"year":"soon"}""");
        Assert.Equal(HttpStatusCode.BadRequest, invalidChange.StatusCode);

        var plate = Plate();
        var body = $$"""{"brand":"Testmobil","model":"Dup {{plate}}","year":2025,"category":"van","fuel":"diesel","transmission":"manual","price_per_day":40,"license_plate":"{{plate}}"}""";
        var first = (await ReadAsync(await SendAsync(HttpMethod.Post, "/api/v1/admin/cars", Owner, body))).GetProperty("car").GetProperty("id").GetString()!;
        try
        {
            var sameSlug = await SendAsync(HttpMethod.Post, "/api/v1/admin/cars", Owner,
                $$"""{"brand":"Testmobil","model":"Dup {{plate}}","year":2025,"category":"van","fuel":"diesel","transmission":"manual","price_per_day":40}""");
            Assert.Equal(HttpStatusCode.Conflict, sameSlug.StatusCode);
            Assert.Equal("A car with this brand, model and year already exists", await ErrorAsync(sameSlug));

            var samePlate = await SendAsync(HttpMethod.Put, $"/api/v1/admin/cars/{TestData.FiatId}", Owner, $$"""{"license_plate":"{{plate}}"}""");
            Assert.Equal(HttpStatusCode.Conflict, samePlate.StatusCode);
            Assert.Equal("A car with this license plate already exists", await ErrorAsync(samePlate));
        }
        finally
        {
            await HideAsync(first);
        }
    }

    [Fact]
    public async Task Images_are_added_by_url_in_order_and_deleted()
    {
        var plate = Plate();
        var id = (await ReadAsync(await SendAsync(HttpMethod.Post, "/api/v1/admin/cars", Owner,
            $$"""{"brand":"Testmobil","model":"Images {{plate}}","year":2025,"category":"van","fuel":"diesel","transmission":"manual","price_per_day":40}""")))
            .GetProperty("car").GetProperty("id").GetString()!;
        try
        {
            var first = await SendAsync(HttpMethod.Post, $"/api/v1/admin/cars/{id}/images/url", Owner, """{"url":"https://img.example.test/a.jpg","alt_text":"A"}""");
            Assert.Equal(HttpStatusCode.Created, first.StatusCode);
            var a = (await ReadAsync(first)).GetProperty("image");
            Assert.Equal((id, 0, true), (a.GetProperty("car_id").GetString(), a.GetProperty("sort_order").GetInt32(), a.GetProperty("is_primary").GetBoolean()));

            var b = (await ReadAsync(await SendAsync(HttpMethod.Post, $"/api/v1/admin/cars/{id}/images/url", Owner, """{"url":"/uploads/b.webp"}"""))).GetProperty("image");
            Assert.Equal((1, false), (b.GetProperty("sort_order").GetInt32(), b.GetProperty("is_primary").GetBoolean()));

            var c = (await ReadAsync(await SendAsync(HttpMethod.Post, $"/api/v1/admin/cars/{id}/images/url", Owner, """{"url":"https://img.example.test/c.jpg","is_primary":true}"""))).GetProperty("image");
            Assert.True(c.GetProperty("is_primary").GetBoolean());

            var images = (await ReadAsync(await SendAsync(HttpMethod.Get, $"/api/v1/admin/cars/{id}", Owner))).GetProperty("car").GetProperty("images").EnumerateArray().ToList();
            Assert.Equal([false, false, true], images.Select(i => i.GetProperty("is_primary").GetBoolean()));

            foreach (var (json, message) in new[]
            {
                ("{}", "URL is required"),
                ("""{"url":"javascript:alert(1)"}""", "url must be an http(s) URL or a path starting with /"),
            })
            {
                var rejected = await SendAsync(HttpMethod.Post, $"/api/v1/admin/cars/{id}/images/url", Owner, json);
                Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
                Assert.Equal(message, await ErrorAsync(rejected));
            }

            var unknownCar = await SendAsync(HttpMethod.Post, $"/api/v1/admin/cars/{Guid.NewGuid()}/images/url", Owner, """{"url":"/uploads/x.webp"}""");
            Assert.Equal(HttpStatusCode.NotFound, unknownCar.StatusCode);
            Assert.Equal("Car not found", await ErrorAsync(unknownCar));

            var imageId = a.GetProperty("id").GetString();
            // The image belongs to this car only.
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Delete, $"/api/v1/admin/cars/{TestData.GolfId}/images/{imageId}", Owner)).StatusCode);
            var deleted = await SendAsync(HttpMethod.Delete, $"/api/v1/admin/cars/{id}/images/{imageId}", Owner);
            Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
            Assert.Equal("Image deleted", (await ReadAsync(deleted)).GetProperty("message").GetString());
            var again = await SendAsync(HttpMethod.Delete, $"/api/v1/admin/cars/{id}/images/{imageId}", Owner);
            Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
            Assert.Equal("Image not found", await ErrorAsync(again));

            // Two images are left (orders 1 and 2): the next goes after them, not at the count.
            var d = (await ReadAsync(await SendAsync(HttpMethod.Post, $"/api/v1/admin/cars/{id}/images/url", Owner, """{"url":"/uploads/d.webp"}"""))).GetProperty("image");
            Assert.Equal((3, false), (d.GetProperty("sort_order").GetInt32(), d.GetProperty("is_primary").GetBoolean()));
        }
        finally
        {
            await HideAsync(id);
        }
    }

    /// <summary>A unique plate, at most 20 characters.</summary>
    private static string Plate() => $"T-{Guid.NewGuid():N}"[..12].ToUpperInvariant();

    /// <summary>Takes a test car off the public list, which the other Fleet tests count.</summary>
    private async Task HideAsync(string id)
    {
        await using var db = await api.OpenDatabaseAsync();
        await db.ExecuteAsync("UPDATE cars SET is_available = false, is_featured = false WHERE id = @id", new { id });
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
