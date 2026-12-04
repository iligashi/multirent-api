using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using MySqlConnector;
using NexoraRent.Core.Tenancy;

namespace NexoraRent.IntegrationTests;

/// <summary>
/// Staff limited to some branches (ADR 18), on a company of each test's own. The member is an
/// administrator, so a refusal comes from the scope and not from a missing permission.
/// </summary>
public class BranchScopeApiTests(ApiFixture api)
{
    private const string Limited = "Your access is limited to some branches; this covers the whole company";
    private const string OutsideScope = "home_branch_id must be one of your branches";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_scoped_member_reaches_only_their_branches_bookings_and_nothing_company_wide()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        await using var db = await api.OpenDatabaseAsync();
        var owner = TestData.RecentToken(world.Ids.Owner);
        var email = $"scoped-{Guid.NewGuid():N}@example.test";
        try
        {
            var (userId, membershipId) = await AddMemberAsync(db, world, email, TenantRoles.Administrator);
            var member = TestData.AccessToken(userId);
            var branch = await AddBranchAsync(db, world);

            var set = await SendAsync(HttpMethod.Put, $"/api/v1/admin/staff/{membershipId}/branches", owner, new { branch_ids = new[] { branch.ToUpperInvariant() } });
            Assert.Equal(HttpStatusCode.OK, set.Status);
            Assert.Equal(new[] { branch }, Strings(set.Body.GetProperty("member").GetProperty("branch_ids")));

            // Both bookings are at the world's first branch: none of theirs.
            Assert.Equal(0, (await SendAsync(HttpMethod.Get, "/api/v1/admin/reservations", member)).Body.GetProperty("total").GetInt32());
            Assert.Equal(new[] { branch }, Ids((await SendAsync(HttpMethod.Get, "/api/v1/admin/branches", member)).Body.GetProperty("branches")));
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Get, $"/api/v1/admin/reservations/{world.Ids.Reservation}/invoice", member)).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Get, $"/api/v1/admin/reservations/{world.Ids.CompletedReservation}/drivers", member)).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Put, $"/api/v1/admin/reservations/{world.Ids.Reservation}/status", member, new { status = "cancelled" })).Status);

            // Routes not made branch-aware refuse them, whatever their roles allow.
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, "/api/v1/admin/cars", member)).Status);
            foreach (var path in new[] { "/api/v1/admin/staff", "/api/v1/admin/revenue", "/api/v1/admin/customers", "/api/v1/admin/expenses" })
            {
                var refused = await SendAsync(HttpMethod.Get, path, member);
                Assert.Equal(HttpStatusCode.Forbidden, refused.Status);
                Assert.Equal(Limited, refused.Body.GetProperty("error").GetString());
            }

            var access = await SendAsync(HttpMethod.Get, "/api/v1/auth/staff/access", member);
            Assert.Equal(new[] { branch }, Strings(Assert.Single(access.Body.GetProperty("companies").EnumerateArray()).GetProperty("branch_ids")));

            // A booking returned at their branch is theirs, with its drivers and invoice.
            await db.ExecuteAsync("UPDATE reservations SET dropoff_location = @branch WHERE tenant_id = @Tenant AND id = @Reservation", new { branch, world.Ids.Tenant, world.Ids.Reservation });
            var list = await SendAsync(HttpMethod.Get, "/api/v1/admin/reservations", member);
            Assert.Equal(new[] { world.Ids.Reservation }, Ids(list.Body.GetProperty("reservations")));
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, $"/api/v1/admin/reservations/{world.Ids.Reservation}/invoice", member)).Status);
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, $"/api/v1/admin/reservations/{world.Ids.Reservation}/drivers", member)).Status);
            var calendar = (await SendAsync(HttpMethod.Get, "/api/v1/admin/reservations/calendar", member)).Body.GetProperty("calendar");
            var car = Assert.Single(calendar.EnumerateArray());
            Assert.Equal(new[] { world.Ids.Reservation }, Ids(car.GetProperty("reservations")));

            // An empty list gives back the whole company, from the next request on.
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, $"/api/v1/admin/staff/{membershipId}/branches", owner, new { branch_ids = Array.Empty<string>() })).Status);
            Assert.Equal(2, (await SendAsync(HttpMethod.Get, "/api/v1/admin/reservations", member)).Body.GetProperty("total").GetInt32());
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, "/api/v1/admin/staff", member)).Status);
        }
        finally
        {
            await db.ExecuteAsync("DELETE FROM users WHERE email = @email", new { email });
        }
    }

    [Fact]
    public async Task A_scoped_member_sees_the_cars_deliveries_and_figures_of_their_branches_only()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        await using var db = await api.OpenDatabaseAsync();
        var owner = TestData.RecentToken(world.Ids.Owner);
        var email = $"scoped-{Guid.NewGuid():N}@example.test";
        try
        {
            var (userId, membershipId) = await AddMemberAsync(db, world, email, TenantRoles.Administrator);
            var member = TestData.AccessToken(userId);
            var branch = await AddBranchAsync(db, world);
            Assert.Equal(HttpStatusCode.OK, (await SetAsync(owner, membershipId, branch)).Status);

            // The car, its booking and that booking's delivery are all at the world's first branch.
            var car = $"/api/v1/admin/cars/{world.Ids.Car}";
            var delivery = $"/api/v1/admin/deliveries/{world.Ids.Delivery}";
            Assert.Contains(world.Ids.Car, Ids((await SendAsync(HttpMethod.Get, "/api/v1/admin/cars", member)).Body.GetProperty("cars")));
            Assert.Equal(0, (await SendAsync(HttpMethod.Get, "/api/v1/admin/cars?scope=mine", member)).Body.GetProperty("total").GetInt32());
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Get, car, member)).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Put, car, member, new { price_per_day = 50 })).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Patch, $"{car}/toggle", member)).Status);
            await AssertErrorAsync(
                SendAsync(HttpMethod.Post, "/api/v1/admin/cars", member, NewCar(world, world.Ids.Location)), HttpStatusCode.BadRequest, OutsideScope);
            await AssertErrorAsync(
                SendAsync(HttpMethod.Post, "/api/v1/admin/cars", member, NewCar(world, homeBranchId: null)), HttpStatusCode.BadRequest, OutsideScope);

            var deliveries = await SendAsync(HttpMethod.Get, "/api/v1/admin/deliveries", member);
            Assert.Equal(0, deliveries.Body.GetProperty("total").GetInt32());
            Assert.Empty(deliveries.Body.GetProperty("deliveries").EnumerateArray());
            Assert.Empty((await SendAsync(HttpMethod.Get, "/api/v1/admin/deliveries/reservations", member)).Body.GetProperty("reservations").EnumerateArray());
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, "/api/v1/admin/deliveries/drivers", member)).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Get, $"{delivery}/locations", member)).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Put, $"{delivery}/status", member, new { status = "in_transit" })).Status);
            await AssertErrorAsync(
                SendAsync(HttpMethod.Post, "/api/v1/admin/deliveries", member, new { reservation_id = world.Ids.Reservation, driver_id = world.Ids.Owner, type = "delivery" }),
                HttpStatusCode.BadRequest, "Reservation not found");

            var dashboard = (await SendAsync(HttpMethod.Get, "/api/v1/admin/dashboard", member)).Body;
            Assert.Equal(0, dashboard.GetProperty("active_reservations").GetInt32());
            Assert.Equal(0, dashboard.GetProperty("available_cars").GetInt32());
            Assert.Equal(0, dashboard.GetProperty("new_customers").GetInt32());
            Assert.Empty(dashboard.GetProperty("status_distribution").EnumerateArray());

            // Once the car is based at their branch and the booking returns there, all of it is theirs.
            await db.ExecuteAsync("""
                UPDATE cars SET home_branch_id = @branch WHERE tenant_id = @Tenant AND id = @Car;
                UPDATE reservations SET dropoff_location = @branch WHERE tenant_id = @Tenant AND id = @Reservation;
                """, new { branch, world.Ids.Tenant, world.Ids.Car, world.Ids.Reservation });
            Assert.Equal(new[] { world.Ids.Car }, Ids((await SendAsync(HttpMethod.Get, "/api/v1/admin/cars?scope=mine", member)).Body.GetProperty("cars")));
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, car, member)).Status);
            await AssertErrorAsync(SendAsync(HttpMethod.Put, car, member, new { home_branch_id = world.Ids.Location }), HttpStatusCode.BadRequest, OutsideScope);
            await AssertErrorAsync(SendAsync(HttpMethod.Put, car, member, new { home_branch_id = (string?)null }), HttpStatusCode.BadRequest, OutsideScope);

            Assert.Equal(new[] { world.Ids.Delivery }, Ids((await SendAsync(HttpMethod.Get, "/api/v1/admin/deliveries", member)).Body.GetProperty("deliveries")));
            Assert.Equal(new[] { world.Ids.Reservation }, Ids((await SendAsync(HttpMethod.Get, "/api/v1/admin/deliveries/reservations", member)).Body.GetProperty("reservations")));
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, $"{delivery}/locations", member)).Status);

            dashboard = (await SendAsync(HttpMethod.Get, "/api/v1/admin/dashboard", member)).Body;
            Assert.Equal(1, dashboard.GetProperty("active_reservations").GetInt32());
            Assert.Equal(1, dashboard.GetProperty("available_cars").GetInt32());

            // The owner still sees the whole company.
            var whole = (await SendAsync(HttpMethod.Get, "/api/v1/admin/dashboard", owner)).Body;
            Assert.Equal(2, whole.GetProperty("status_distribution").EnumerateArray().Sum(status => status.GetProperty("count").GetInt32()));
        }
        finally
        {
            await db.ExecuteAsync("DELETE FROM users WHERE email = @email", new { email });
        }
    }

    [Fact]
    public async Task Owners_are_never_scoped_and_only_company_branches_can_be_given()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        await using var db = await api.OpenDatabaseAsync();
        var owner = TestData.RecentToken(world.Ids.Owner);
        var adminEmail = $"admin-{Guid.NewGuid():N}@example.test";
        var ownerEmail = $"owner-{Guid.NewGuid():N}@example.test";
        var agentEmail = $"agent-{Guid.NewGuid():N}@example.test";
        try
        {
            var (adminUser, _) = await AddMemberAsync(db, world, adminEmail, TenantRoles.Administrator);
            var (_, ownerMembership) = await AddMemberAsync(db, world, ownerEmail, TenantRoles.Owner);
            var (_, agentMembership) = await AddMemberAsync(db, world, agentEmail, TenantRoles.ReservationAgent);
            var admin = TestData.AccessToken(adminUser);
            var branch = world.Ids.Location;

            await AssertErrorAsync(SetAsync(owner, world.Ids.Membership, branch), HttpStatusCode.Conflict, "You cannot change your own roles or access");
            await AssertErrorAsync(SetAsync(owner, ownerMembership, branch), HttpStatusCode.Conflict, "An owner always works across the whole company");
            await AssertErrorAsync(SetAsync(admin, ownerMembership, branch), HttpStatusCode.Forbidden, "Only an owner can invite or change an owner");
            await AssertErrorAsync(SetAsync(admin, agentMembership, Guid.NewGuid().ToString()), HttpStatusCode.BadRequest, "branch_ids must be branches of this company");
            Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Put, $"/api/v1/admin/staff/{agentMembership}/branches", admin, new { branch_ids = "x" })).Status);

            // Set by an administrator, then cleared by making them an owner.
            Assert.Equal(HttpStatusCode.OK, (await SetAsync(admin, agentMembership, branch)).Status);
            var listed = (await SendAsync(HttpMethod.Get, "/api/v1/admin/staff", owner)).Body.GetProperty("members").EnumerateArray()
                .Single(member => member.GetProperty("membership_id").GetString() == agentMembership);
            Assert.Equal(new[] { branch }, Strings(listed.GetProperty("branch_ids")));
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, $"/api/v1/admin/staff/{agentMembership}/roles", owner, new { role_keys = new[] { TenantRoles.Owner } })).Status);
            Assert.Equal(0, await db.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM membership_branch_scopes WHERE tenant_id = @Tenant AND membership_id = @agentMembership", new { world.Ids.Tenant, agentMembership }));
        }
        finally
        {
            await db.ExecuteAsync("DELETE FROM users WHERE email IN @emails", new { emails = new[] { adminEmail, ownerEmail, agentEmail } });
        }
    }

    /// <summary>A valid new car of the world's company (each call unique), based at <paramref name="homeBranchId"/>.</summary>
    private static object NewCar(TenantWorld world, string? homeBranchId)
    {
        var unique = Guid.NewGuid().ToString("N")[..8];
        return new
        {
            brand = world.Ids.Marker,
            model = unique,
            year = 2024,
            category = "economy",
            fuel = "petrol",
            transmission = "manual",
            license_plate = unique,
            price_per_day = 40,
            home_branch_id = homeBranchId,
        };
    }

    private Task<(HttpStatusCode Status, JsonElement Body)> SetAsync(string token, string membershipId, string branchId) =>
        SendAsync(HttpMethod.Put, $"/api/v1/admin/staff/{membershipId}/branches", token, new { branch_ids = new[] { branchId } });

    private static async Task<(string UserId, string MembershipId)> AddMemberAsync(MySqlConnection db, TenantWorld world, string email, string role)
    {
        var userId = Guid.NewGuid().ToString();
        var membershipId = Guid.NewGuid().ToString();
        await db.ExecuteAsync("""
            INSERT INTO users (id, email, password_hash, first_name, last_name) VALUES (@userId, @email, 'x', 'Test', 'Member');
            INSERT INTO tenant_memberships (id, tenant_id, user_id, status) VALUES (@membershipId, @Tenant, @userId, 'active');
            INSERT INTO membership_role_assignments (tenant_id, membership_id, role_key) VALUES (@Tenant, @membershipId, @role);
            """, new { userId, membershipId, email, role, world.Ids.Tenant });
        return (userId, membershipId);
    }

    private static async Task<string> AddBranchAsync(MySqlConnection db, TenantWorld world)
    {
        var id = Guid.NewGuid().ToString();
        await db.ExecuteAsync(
            "INSERT INTO branches (id, tenant_id, name, city, is_active) VALUES (@id, @Tenant, @Marker, 'Prishtina', true)",
            new { id, world.Ids.Tenant, world.Ids.Marker });
        return id;
    }

    private static IEnumerable<string> Strings(JsonElement list) => list.EnumerateArray().Select(item => item.GetString()!);

    private static IEnumerable<string> Ids(JsonElement list) => list.EnumerateArray().Select(item => item.GetProperty("id").GetString()!);

    private static async Task AssertErrorAsync(Task<(HttpStatusCode Status, JsonElement Body)> pending, HttpStatusCode status, string error)
    {
        var response = await pending;
        Assert.Equal(status, response.Status);
        Assert.Equal(error, response.Body.GetProperty("error").GetString());
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(HttpMethod method, string path, string? token, object? body = null)
    {
        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        using var response = await api.CreateClient().SendAsync(request, Cancel);
        // The invoice answers with a PDF: only JSON is parsed.
        if (response.Content.Headers.ContentType?.MediaType != "application/json")
        {
            return (response.StatusCode, default);
        }

        var text = await response.Content.ReadAsStringAsync(Cancel);
        return (response.StatusCode, JsonDocument.Parse(text).RootElement.Clone());
    }
}
