using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using NexoraRent.Api.Auth;

namespace NexoraRent.IntegrationTests;

/// <summary>
/// A car's home branch and the branches a brand offers (ADR 16), on a company of each test's own.
/// The test company's brand starts out offering its one branch, where its one car lives
/// (<see cref="TenantWorld"/>); each test adds a second branch and a car living there.
/// </summary>
public class BranchLinkApiTests(ApiFixture api)
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_brand_shows_and_books_only_its_branches_and_their_cars()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        var (far, farCar, farSlug) = await AddFarBranchAndCarAsync(world);

        // The brand offers the first branch only: the far branch and its car are not in its store.
        var branches = await StoreGetAsync(world, "/api/v1/branches");
        Assert.Equal(new[] { world.Ids.Location }, Ids(branches.GetProperty("branches")));
        Assert.Equal(new[] { world.Ids.Location }, Ids((await StoreGetAsync(world, "/api/v1/locations")).GetProperty("locations")));
        Assert.DoesNotContain(farCar, Ids((await StoreGetAsync(world, "/api/v1/cars")).GetProperty("cars")));
        Assert.Contains(world.Ids.Car, Ids((await StoreGetAsync(world, "/api/v1/cars")).GetProperty("cars")));
        Assert.Equal(HttpStatusCode.NotFound, (await StoreSendAsync(world, HttpMethod.Get, $"/api/v1/cars/{farSlug}")).Status);

        var farCarBooking = await StoreSendAsync(world, HttpMethod.Post, "/api/v1/reservations", Booking(farCar, world.Ids.Location, world.Ids.Location));
        Assert.Equal(HttpStatusCode.NotFound, farCarBooking.Status);
        Assert.Equal("Car not found", farCarBooking.Body.GetProperty("error").GetString());

        var farReturn = await StoreSendAsync(world, HttpMethod.Post, "/api/v1/reservations", Booking(world.Ids.Car, world.Ids.Location, far));
        Assert.Equal(HttpStatusCode.BadRequest, farReturn.Status);
        Assert.Equal("Pickup and dropoff locations must be active", farReturn.Body.GetProperty("error").GetString());

        // Staff are not narrowed by a brand: both branches and both cars.
        var staffBranches = await StaffSendAsync(world, HttpMethod.Get, "/api/v1/admin/branches");
        Assert.Contains(far, Ids(staffBranches.Body.GetProperty("branches")));
        Assert.Contains(farCar, Ids((await StaffSendAsync(world, HttpMethod.Get, "/api/v1/admin/cars")).Body.GetProperty("cars")));

        // Offering every branch again (an empty list): the far car is bookable, also one-way.
        var reset = await StaffSendAsync(world, HttpMethod.Put, $"/api/v1/admin/brands/{world.Ids.Brand}/branches", new { branch_ids = Array.Empty<string>() });
        Assert.Equal(HttpStatusCode.OK, reset.Status);
        Assert.Empty(reset.Body.GetProperty("brand").GetProperty("branch_ids").EnumerateArray());
        Assert.Contains(far, Ids((await StoreGetAsync(world, "/api/v1/branches")).GetProperty("branches")));
        Assert.Equal(HttpStatusCode.OK, (await StoreSendAsync(world, HttpMethod.Get, $"/api/v1/cars/{farSlug}")).Status);
        Assert.Equal(HttpStatusCode.Created, (await StoreSendAsync(world, HttpMethod.Post, "/api/v1/reservations", Booking(farCar, far, world.Ids.Location))).Status);
    }

    [Fact]
    public async Task Brand_branches_are_listed_and_replaced_with_the_company_s_branches_only()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        var (far, _, _) = await AddFarBranchAndCarAsync(world);
        await using var other = await TenantWorld.CreateAsync(api);
        var path = $"/api/v1/admin/brands/{world.Ids.Brand}/branches";

        var listed = (await StaffSendAsync(world, HttpMethod.Get, "/api/v1/admin/brands")).Body.GetProperty("brands").EnumerateArray().Single();
        Assert.Equal(world.Ids.Brand, listed.GetProperty("id").GetString());
        Assert.Equal(new[] { world.Ids.Location }, listed.GetProperty("branch_ids").EnumerateArray().Select(id => id.GetString()!));

        // Duplicates are kept once; ids in either case name the same branch.
        var saved = await StaffSendAsync(world, HttpMethod.Put, path, new { branch_ids = new[] { far, far.ToUpperInvariant(), world.Ids.Location } });
        Assert.Equal(HttpStatusCode.OK, saved.Status);
        Assert.Equal(new[] { far, world.Ids.Location }.Order(StringComparer.Ordinal), saved.Body.GetProperty("brand").GetProperty("branch_ids").EnumerateArray().Select(id => id.GetString()!));

        var foreign = await StaffSendAsync(world, HttpMethod.Put, path, new { branch_ids = new[] { far, other.Ids.Location } });
        Assert.Equal(HttpStatusCode.BadRequest, foreign.Status);
        Assert.Equal("branch_ids must all be branches of this company", foreign.Body.GetProperty("error").GetString());

        foreach (var body in new object[] { new { branch_ids = "all" }, new { branch_ids = new[] { "not-an-id" } }, new { } })
        {
            var bad = await StaffSendAsync(world, HttpMethod.Put, path, body);
            Assert.Equal(HttpStatusCode.BadRequest, bad.Status);
            Assert.Equal("branch_ids must be a list of at most 500 branch ids", bad.Body.GetProperty("error").GetString());
        }

        Assert.Equal(HttpStatusCode.NotFound, (await StaffSendAsync(world, HttpMethod.Put, $"/api/v1/admin/brands/{other.Ids.Brand}/branches", new { branch_ids = Array.Empty<string>() })).Status);

        // Refused writes changed nothing.
        await using var db = await api.OpenDatabaseAsync();
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM brand_branches WHERE tenant_id = @Tenant", new { world.Ids.Tenant }));
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM brand_branches WHERE tenant_id = @Tenant", new { other.Ids.Tenant }));
    }

    [Fact]
    public async Task A_car_s_home_branch_must_be_an_open_branch_of_the_company()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        var (far, farCar, _) = await AddFarBranchAndCarAsync(world);
        await using var other = await TenantWorld.CreateAsync(api);
        var path = $"/api/v1/admin/cars/{world.Ids.Car}";

        var moved = await StaffSendAsync(world, HttpMethod.Put, path, new { home_branch_id = far });
        Assert.Equal(HttpStatusCode.OK, moved.Status);
        Assert.Equal(far, moved.Body.GetProperty("car").GetProperty("home_branch_id").GetString());

        var foreign = await StaffSendAsync(world, HttpMethod.Put, path, new { home_branch_id = other.Ids.Location });
        Assert.Equal(HttpStatusCode.BadRequest, foreign.Status);
        Assert.Equal("home_branch_id must be a branch of this company", foreign.Body.GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await StaffSendAsync(world, HttpMethod.Put, path, new { home_branch_id = 7 })).Status);

        // Closing the far branch: its car keeps it, also when the form sends it again, but no car moves there.
        await using (var db = await api.OpenDatabaseAsync())
        {
            await db.ExecuteAsync("UPDATE branches SET is_active = FALSE WHERE tenant_id = @Tenant AND id = @far", new { world.Ids.Tenant, far });
        }

        Assert.Equal(HttpStatusCode.OK, (await StaffSendAsync(world, HttpMethod.Put, $"/api/v1/admin/cars/{farCar}", new { home_branch_id = far, color = "Blue" })).Status);
        Assert.Equal(HttpStatusCode.OK, (await StaffSendAsync(world, HttpMethod.Put, path, new { home_branch_id = far })).Status);
        var back = await StaffSendAsync(world, HttpMethod.Put, path, new { home_branch_id = world.Ids.Location });
        Assert.Equal(HttpStatusCode.OK, back.Status);
        var refused = await StaffSendAsync(world, HttpMethod.Put, path, new { home_branch_id = far });
        Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
        Assert.Equal("home_branch_id is a closed branch", refused.Body.GetProperty("error").GetString());

        // A field left out keeps the branch; null clears it.
        Assert.Equal(world.Ids.Location, (await StaffSendAsync(world, HttpMethod.Put, path, new { color = "Green" })).Body.GetProperty("car").GetProperty("home_branch_id").GetString());
        var cleared = await StaffSendAsync(world, HttpMethod.Put, path, new { home_branch_id = (string?)null });
        Assert.Equal(JsonValueKind.Null, cleared.Body.GetProperty("car").GetProperty("home_branch_id").ValueKind);

        var created = await StaffSendAsync(world, HttpMethod.Post, "/api/v1/admin/cars", new
        {
            brand = "Matrix", model = $"Home {world.Ids.Tenant[..8]}", year = 2031, category = "economy", fuel = "petrol", transmission = "manual",
            price_per_day = 20, home_branch_id = world.Ids.Location,
        });
        Assert.Equal(HttpStatusCode.Created, created.Status);
        Assert.Equal(world.Ids.Location, created.Body.GetProperty("car").GetProperty("home_branch_id").GetString());
    }

    /// <summary>A second branch, not offered by the brand, and a car living there.</summary>
    private async Task<(string Branch, string Car, string Slug)> AddFarBranchAndCarAsync(TenantWorld world)
    {
        var branch = Guid.NewGuid().ToString();
        var car = Guid.NewGuid().ToString();
        var slug = $"far-{car[..8]}";
        await using var db = await api.OpenDatabaseAsync();
        await db.ExecuteAsync("""
            INSERT INTO branches (id, tenant_id, name, city, is_active) VALUES (@branch, @Tenant, CONCAT('Far ', @branch), 'Peja', TRUE);
            INSERT INTO cars (id, tenant_id, brand, model, year, slug, category, fuel, transmission, license_plate, price_per_day, is_available, home_branch_id)
              VALUES (@car, @Tenant, 'Far', 'Away', 2024, @slug, 'economy', 'petrol', 'manual', @slug, 25.00, TRUE, @branch);
            """, new { branch, car, slug, world.Ids.Tenant });
        return (branch, car, slug);
    }

    private static object Booking(string car, string pickup, string dropoff) => new
    {
        car_id = car,
        pickup_location = pickup,
        dropoff_location = dropoff,
        pickup_date = "2033-05-01T10:00:00",
        dropoff_date = "2033-05-03T10:00:00",
        guest_name = "Branch Guest",
        guest_email = "branch@example.test",
        guest_phone = "+38344111222",
    };

    private static IEnumerable<string> Ids(JsonElement list) => list.EnumerateArray().Select(item => item.GetProperty("id").GetString()!);

    private async Task<JsonElement> StoreGetAsync(TenantWorld world, string path)
    {
        var (status, body) = await StoreSendAsync(world, HttpMethod.Get, path);
        Assert.Equal(HttpStatusCode.OK, status);
        return body;
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> StoreSendAsync(TenantWorld world, HttpMethod method, string path, object? body = null)
    {
        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
        request.Headers.Add(StorefrontEdge.HostHeader, world.Ids.Host);
        request.Headers.Add(StorefrontEdge.KeyHeader, ApiFixture.StorefrontEdgeKey);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        return await SendAsync(request);
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> StaffSendAsync(TenantWorld world, HttpMethod method, string path, object? body = null)
    {
        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", TestData.AccessToken(world.Ids.Owner));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        return await SendAsync(request);
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(HttpRequestMessage request)
    {
        using var response = await api.CreateClient().SendAsync(request, Cancel);
        var text = await response.Content.ReadAsStringAsync(Cancel);
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }
}
