using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using NexoraRent.Core.Tenancy;

namespace NexoraRent.IntegrationTests;

/// <summary>
/// Bulk actions: each id is handled as by its own route and answered on its own. Another
/// company's ids are "not found" and its rows are left alone, so the cross-tenant matrix lists
/// these routes as exempt and this class probes them.
/// </summary>
public class BulkActionsApiTests(ApiFixture api)
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Each_id_is_done_or_refused_on_its_own_and_other_companies_rows_are_left_alone()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        await using var other = await TenantWorld.CreateAsync(api);
        await using var db = await api.OpenDatabaseAsync();
        var owner = TestData.AccessToken(world.Ids.Owner);
        var missing = Guid.NewGuid().ToString();
        var before = await other.SnapshotAsync();

        var cars = await SendAsync("/api/v1/admin/cars/bulk/availability", owner, new { ids = new[] { world.Ids.Car, other.Ids.Car, missing }, is_available = false });
        AssertOutcomes(cars, world.Ids.Car, "Car not found", other.Ids.Car, missing);
        Assert.False(await db.ExecuteScalarAsync<bool>("SELECT is_available FROM cars WHERE id = @Car", new { world.Ids.Car }));

        var reviews = await SendAsync("/api/v1/admin/reviews/bulk/approval", owner, new { ids = new[] { world.Ids.Review, other.Ids.Review }, approved = false });
        AssertOutcomes(reviews, world.Ids.Review, "Review not found", other.Ids.Review);
        Assert.False(await db.ExecuteScalarAsync<bool>("SELECT is_approved FROM reviews WHERE id = @Review", new { world.Ids.Review }));

        var messages = await SendAsync("/api/v1/admin/messages/bulk/read", owner, new { ids = new[] { world.Ids.Message, other.Ids.Message } });
        AssertOutcomes(messages, world.Ids.Message, "Message not found", other.Ids.Message);
        Assert.True(await db.ExecuteScalarAsync<bool>("SELECT is_read FROM contact_messages WHERE id = @Message", new { world.Ids.Message }));

        var bookings = await SendAsync(
            "/api/v1/admin/reservations/bulk/status", owner, new { ids = new[] { world.Ids.Reservation, other.Ids.Reservation }, status = "cancelled" });
        AssertOutcomes(bookings, world.Ids.Reservation, "Reservation not found", other.Ids.Reservation);
        Assert.Equal("cancelled", await db.ExecuteScalarAsync<string>("SELECT status FROM reservations WHERE id = @Reservation", new { world.Ids.Reservation }));

        Assert.Equal(before, await other.SnapshotAsync());

        // One audit row per request, with the ids done and how many failed.
        var summary = await db.ExecuteScalarAsync<string>(
            "SELECT change_summary FROM admin_audit_log WHERE tenant_id = @Tenant AND action = 'post /api/v1/admin/cars/bulk/availability'", new { world.Ids.Tenant });
        using var audit = JsonDocument.Parse(summary!);
        Assert.Equal(new[] { world.Ids.Car }, audit.RootElement.GetProperty("ids").EnumerateArray().Select(id => id.GetString()));
        Assert.Equal(2, audit.RootElement.GetProperty("failed").GetInt32());
        Assert.False(audit.RootElement.GetProperty("change").GetProperty("is_available").GetBoolean());
    }

    [Theory]
    [InlineData("/api/v1/admin/cars/bulk/availability", """{"ids":[],"is_available":true}""", "ids must be a list of 1 to 100 ids")]
    [InlineData("/api/v1/admin/cars/bulk/availability", """{"ids":["a"]}""", "is_available must be true or false")]
    [InlineData("/api/v1/admin/reviews/bulk/approval", """{"ids":["a"],"approved":"yes"}""", "approved must be true or false")]
    [InlineData("/api/v1/admin/messages/bulk/read", """{"ids":"a"}""", "ids must be a list of 1 to 100 ids")]
    [InlineData("/api/v1/admin/reservations/bulk/status", """{"ids":["a"],"status":"lost"}""", null)]
    public async Task A_malformed_bulk_body_is_refused_before_anything_changes(string path, string json, string? error)
    {
        await using var world = await TenantWorld.CreateAsync(api);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(path, UriKind.Relative))
        {
            Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", TestData.AccessToken(world.Ids.Owner));
        using var response = await api.CreateClient().SendAsync(request, Cancel);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        if (error is not null)
        {
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Cancel));
            Assert.Equal(error, body.RootElement.GetProperty("error").GetString());
        }
    }

    [Fact]
    public async Task A_scoped_member_changes_only_what_is_at_their_branches_and_needs_the_permission()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        await using var db = await api.OpenDatabaseAsync();
        var adminEmail = $"bulk-admin-{Guid.NewGuid():N}@example.test";
        var agentEmail = $"bulk-agent-{Guid.NewGuid():N}@example.test";
        try
        {
            var admin = TestData.AccessToken(await AddScopedMemberAsync(db, world, adminEmail, TenantRoles.Administrator));
            var agent = TestData.AccessToken(await AddScopedMemberAsync(db, world, agentEmail, TenantRoles.ReservationAgent));

            // The world's car and bookings are at its first branch, not the member's.
            AssertOutcomes(
                await SendAsync("/api/v1/admin/cars/bulk/availability", admin, new { ids = new[] { world.Ids.Car }, is_available = false }), null, "Car not found", world.Ids.Car);
            AssertOutcomes(
                await SendAsync("/api/v1/admin/reservations/bulk/status", admin, new { ids = new[] { world.Ids.Reservation }, status = "cancelled" }),
                null, "Reservation not found", world.Ids.Reservation);
            Assert.True(await db.ExecuteScalarAsync<bool>("SELECT is_available FROM cars WHERE id = @Car", new { world.Ids.Car }));
            Assert.Equal("confirmed", await db.ExecuteScalarAsync<string>("SELECT status FROM reservations WHERE id = @Reservation", new { world.Ids.Reservation }));

            // Reviews and messages cover the whole company: closed to scoped staff. Cars need fleet.manage.
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync("/api/v1/admin/reviews/bulk/approval", admin, new { ids = new[] { world.Ids.Review }, approved = false })).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync("/api/v1/admin/messages/bulk/read", admin, new { ids = new[] { world.Ids.Message } })).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync("/api/v1/admin/cars/bulk/availability", agent, new { ids = new[] { world.Ids.Car }, is_available = false })).Status);
        }
        finally
        {
            await db.ExecuteAsync("DELETE FROM users WHERE email IN @emails", new { emails = new[] { adminEmail, agentEmail } });
        }
    }

    /// <summary>A member of the world's company with <paramref name="role"/>, limited to a new branch of their own.</summary>
    private static async Task<string> AddScopedMemberAsync(MySqlConnector.MySqlConnection db, TenantWorld world, string email, string role)
    {
        var userId = Guid.NewGuid().ToString();
        var membershipId = Guid.NewGuid().ToString();
        var branchId = Guid.NewGuid().ToString();
        await db.ExecuteAsync("""
            INSERT INTO users (id, email, password_hash, first_name, last_name) VALUES (@userId, @email, 'x', 'Bulk', 'Member');
            INSERT INTO tenant_memberships (id, tenant_id, user_id, status) VALUES (@membershipId, @Tenant, @userId, 'active');
            INSERT INTO membership_role_assignments (tenant_id, membership_id, role_key) VALUES (@Tenant, @membershipId, @role);
            INSERT INTO branches (id, tenant_id, name, city, is_active) VALUES (@branchId, @Tenant, @Marker, 'Prishtina', true);
            INSERT INTO membership_branch_scopes (tenant_id, membership_id, branch_id) VALUES (@Tenant, @membershipId, @branchId);
            """, new { userId, membershipId, branchId, email, role, world.Ids.Tenant, world.Ids.Marker });
        return userId;
    }

    /// <summary>The answer lists <paramref name="done"/> as done (if given) and every one of <paramref name="refused"/> with <paramref name="error"/>, in order.</summary>
    private static void AssertOutcomes((HttpStatusCode Status, JsonElement Body) response, string? done, string error, params string[] refused)
    {
        Assert.Equal(HttpStatusCode.OK, response.Status);
        var results = response.Body.GetProperty("results").EnumerateArray().ToList();
        var expected = (done is null ? refused : [done, .. refused]).ToList();
        Assert.Equal(expected, results.Select(result => result.GetProperty("id").GetString()));
        Assert.Equal(done is null ? 0 : 1, response.Body.GetProperty("done").GetInt32());
        foreach (var result in results)
        {
            var ok = result.GetProperty("id").GetString() == done;
            Assert.Equal(ok, result.GetProperty("ok").GetBoolean());
            if (!ok)
            {
                Assert.Equal(error, result.GetProperty("error").GetString());
            }
        }
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(string path, string token, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(path, UriKind.Relative)) { Content = JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await api.CreateClient().SendAsync(request, Cancel);
        var text = await response.Content.ReadAsStringAsync(Cancel);
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }
}
