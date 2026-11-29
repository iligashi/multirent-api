using System.Globalization;
using System.Text.Json;
using Dapper;

namespace NexoraRent.ParityTests;

/// <summary>
/// Compares the <c>/admin/cars</c> routes on Express and .NET. Each API makes its own car (brand
/// <c>Parity made</c>; the slug is unique, so the models differ) and both are removed afterwards
/// with their images.
/// </summary>
[Collection(ParityEnvironment.SharedDatabase)]
public class AdminCarParityTests
{
    private const string MadeBrand = "Parity made";

    /// <summary>
    /// Each API writes its own row. Express returns <c>features</c> of a new or changed car as the
    /// stored JSON text and .NET as a list (Known differences), so it is compared on its own.
    /// </summary>
    private static readonly HashSet<string> WrittenKeys = new(StringComparer.Ordinal)
    {
        "id", "car_id", "created_at", "updated_at", "model", "slug", "features",
    };

    [Fact]
    public async Task Access_rules_match()
    {
        var customer = await AdminParity.TokenForRoleAsync("customer");
        var staff = await AdminParity.TokenForRoleAsync("staff");
        var car = await SeededCarAsync();

        await AdminParity.AssertSameAsync(HttpMethod.Get, $"/api/v1/admin/cars/{car}", null, token: null);
        await AdminParity.AssertSameAsync(HttpMethod.Get, $"/api/v1/admin/cars/{car}", null, customer);
        await AdminParity.AssertSameAsync(HttpMethod.Post, "/api/v1/admin/cars", "{}", staff);
        await AdminParity.AssertSameAsync(HttpMethod.Patch, $"/api/v1/admin/cars/{car}/toggle", null, staff);
        await AdminParity.AssertSameAsync(HttpMethod.Post, $"/api/v1/admin/cars/{car}/images/url", "{}", staff);
    }

    [Fact]
    public async Task Reads_match()
    {
        var staff = await AdminParity.TokenForRoleAsync("staff");

        await AdminParity.AssertSameAsync(HttpMethod.Get, $"/api/v1/admin/cars/{await SeededCarAsync()}", null, staff);
        await AdminParity.AssertSameAsync(HttpMethod.Get, $"/api/v1/admin/cars/{Guid.NewGuid()}", null, staff);
    }

    [Fact]
    public async Task Cars_are_created_changed_toggled_and_deactivated_alike()
    {
        var owner = await AdminParity.TokenForRoleAsync("owner");
        var run = Guid.NewGuid().ToString("N")[..8];
        try
        {
            var express = await CreateAsync(ParityEnvironment.ExpressUrl!, $"Express {run}", owner);
            var dotnet = await CreateAsync(ParityEnvironment.DotnetUrl!, $"Dotnet {run}", owner);
            AssertSame("POST /admin/cars", express, dotnet);
            var (expressId, dotnetId) = (Id(express, "car"), Id(dotnet, "car"));

            foreach (var body in new[]
            {
                """{"mileage":1200,"color":"Blue","features":["Roof box"],"is_featured":true}""",
                """{"price_per_week":"300","deposit":150,"seats":7}""",
                "{}",
            })
            {
                await AssertPairAsync(HttpMethod.Put, "/api/v1/admin/cars/{0}", expressId, dotnetId, body, owner);
            }

            await AssertPairAsync(HttpMethod.Patch, "/api/v1/admin/cars/{0}/toggle", expressId, dotnetId, null, owner);
            await AssertPairAsync(HttpMethod.Patch, "/api/v1/admin/cars/{0}/toggle", expressId, dotnetId, null, owner);
            await AssertPairAsync(HttpMethod.Delete, "/api/v1/admin/cars/{0}", expressId, dotnetId, null, owner);
            await AssertPairAsync(HttpMethod.Get, "/api/v1/admin/cars/{0}", expressId, dotnetId, null, owner);

            var missing = Guid.NewGuid();
            await AdminParity.AssertSameAsync(HttpMethod.Put, $"/api/v1/admin/cars/{missing}", "{}", owner);
            await AdminParity.AssertSameAsync(HttpMethod.Delete, $"/api/v1/admin/cars/{missing}", null, owner);
            await AdminParity.AssertSameAsync(HttpMethod.Patch, $"/api/v1/admin/cars/{missing}/toggle", null, owner);
        }
        finally
        {
            await CleanUpAsync();
        }
    }

    [Fact]
    public async Task Images_are_added_and_deleted_alike()
    {
        var owner = await AdminParity.TokenForRoleAsync("owner");
        var run = Guid.NewGuid().ToString("N")[..8];
        try
        {
            var expressId = Id(await CreateAsync(ParityEnvironment.ExpressUrl!, $"Express images {run}", owner), "car");
            var dotnetId = Id(await CreateAsync(ParityEnvironment.DotnetUrl!, $"Dotnet images {run}", owner), "car");

            const string images = "/api/v1/admin/cars/{0}/images/url";
            await AssertPairAsync(HttpMethod.Post, images, expressId, dotnetId, "{}", owner);
            var (expressFirst, dotnetFirst) = await AssertPairAsync(
                HttpMethod.Post, images, expressId, dotnetId, """{"url":"https://img.example.test/parity-a.jpg","alt_text":"Front"}""", owner);
            await AssertPairAsync(HttpMethod.Post, images, expressId, dotnetId, """{"url":"/uploads/parity-b.webp","alt_text":""}""", owner);
            await AssertPairAsync(HttpMethod.Post, images, expressId, dotnetId, """{"url":"https://img.example.test/parity-c.jpg","is_primary":true}""", owner);
            await AssertPairAsync(HttpMethod.Get, "/api/v1/admin/cars/{0}", expressId, dotnetId, null, owner);

            var expressImage = expressFirst.GetProperty("image").GetProperty("id").GetString();
            var dotnetImage = dotnetFirst.GetProperty("image").GetProperty("id").GetString();
            await AssertPairAsync(HttpMethod.Delete, $"/api/v1/admin/cars/{{0}}/images/{expressImage}", expressId, dotnetId, null, owner, dotnetPathFormat: $"/api/v1/admin/cars/{{0}}/images/{dotnetImage}");
            await AssertPairAsync(HttpMethod.Delete, $"/api/v1/admin/cars/{{0}}/images/{expressImage}", expressId, dotnetId, null, owner, dotnetPathFormat: $"/api/v1/admin/cars/{{0}}/images/{dotnetImage}");
        }
        finally
        {
            await CleanUpAsync();
        }
    }

    private static Task<(int Status, JsonElement Body)> CreateAsync(Uri api, string model, string token) =>
        AdminParity.SendAsync(api, HttpMethod.Post, "/api/v1/admin/cars", $$"""
            {"brand":"{{MadeBrand}}","model":"{{model}}","year":2025,"category":"van","fuel":"electric","transmission":"automatic",
             "seats":5,"doors":4,"horsepower":150,"engine_cc":0,"color":"White","mileage":0,"price_per_day":"55.50",
             "price_per_week":null,"deposit":0,"description":"Parity car","features":["GPS","Bluetooth"],"is_featured":false}
            """, token);

    /// <summary>Sends the same request to the row each API made and compares the answers.</summary>
    private static async Task<(JsonElement Express, JsonElement Dotnet)> AssertPairAsync(
        HttpMethod method, string pathFormat, string expressId, string dotnetId, string? body, string token,
        string? dotnetPathFormat = null)
    {
        var express = await AdminParity.SendAsync(ParityEnvironment.ExpressUrl!, method, Format(pathFormat, expressId), body, token);
        var dotnet = await AdminParity.SendAsync(ParityEnvironment.DotnetUrl!, method, Format(dotnetPathFormat ?? pathFormat, dotnetId), body, token);
        AssertSame($"{method} {pathFormat} {body}", express, dotnet);
        return (express.Body, dotnet.Body);
    }

    private static void AssertSame(string label, (int Status, JsonElement Body) express, (int Status, JsonElement Body) dotnet)
    {
        Assert.True(express.Status == dotnet.Status, $"{label}: {express.Status} vs {dotnet.Status}{Environment.NewLine}{express.Body}{Environment.NewLine}{dotnet.Body}");
        var differences = JsonParity.Compare(express.Body, dotnet.Body, ignoredKeys: WrittenKeys);
        Assert.True(differences.Count == 0, $"{label}: {string.Join("; ", differences)}");

        if (express.Body.TryGetProperty("car", out var expressCar) && expressCar.TryGetProperty("features", out var expressFeatures))
        {
            Assert.Equal(Features(expressFeatures), Features(dotnet.Body.GetProperty("car").GetProperty("features")));
        }
    }

    /// <summary>A features value as a list, whether it came as JSON text (Express) or a list.</summary>
    private static List<string?> Features(JsonElement value)
    {
        var list = value.ValueKind == JsonValueKind.String ? JsonDocument.Parse(value.GetString()!).RootElement : value;
        return [.. list.EnumerateArray().Select(f => f.GetString())];
    }

    private static string Id((int Status, JsonElement Body) response, string property)
    {
        Assert.True(response.Status == 201, $"create: {response.Status} {response.Body}");
        return response.Body.GetProperty(property).GetProperty("id").GetString()!;
    }

    private static string Format(string pathFormat, string id) => string.Format(CultureInfo.InvariantCulture, pathFormat, id);

    /// <summary>An available car with images, the same one for both APIs.</summary>
    private static async Task<string> SeededCarAsync()
    {
        await using var db = await ParityEnvironment.OpenDatabaseAsync();
        return await db.QuerySingleAsync<string>(
            "SELECT c.id FROM cars c WHERE c.brand <> @brand AND EXISTS (SELECT 1 FROM car_images i WHERE i.car_id = c.id) ORDER BY c.slug LIMIT 1",
            new { brand = MadeBrand });
    }

    private static async Task CleanUpAsync()
    {
        await using var db = await ParityEnvironment.OpenDatabaseAsync();
        await db.ExecuteAsync("DELETE FROM cars WHERE brand = @brand", new { brand = MadeBrand });
    }
}
