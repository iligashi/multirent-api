using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using NexoraRent.Core.Drivers;

namespace NexoraRent.IntegrationTests;

/// <summary>
/// Drivers, their documents and the pick-up check (docs/adr/0012-rental-drivers-and-documents.md):
/// only owners and administrators see or change them, every view is audited, keys are handed over
/// only to cleared drivers, and the documents are removed a year after the rental closes.
/// </summary>
public class RentalDriverApiTests(ApiFixture api)
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Drivers_are_checked_on_save_and_pickup_waits_for_all_of_them()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        var ids = world.Ids;
        var drivers = $"/api/v1/admin/reservations/{ids.Reservation}/drivers";

        var (status, list) = await SendAsync(HttpMethod.Get, drivers, ids.Owner);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.False(list.GetProperty("ready_for_pickup").GetBoolean());
        Assert.Equal(["no_primary_driver"], Strings(list.GetProperty("pickup_problems")));

        // The reservation is tomorrow to the day after: a driver born 20 years ago is too young.
        var (created, body) = await SendAsync(HttpMethod.Post, drivers, ids.Owner, Driver(isPrimary: true, bornYearsAgo: 20, licenceYears: 1));
        Assert.Equal(HttpStatusCode.Created, created);
        var primary = body.GetProperty("driver");
        Assert.Equal("failed", primary.GetProperty("check_result").GetString());
        Assert.Equal(["under_minimum_age", "licence_too_recent"], Strings(primary.GetProperty("check_failures")));
        Assert.Equal(ids.Owner, primary.GetProperty("checked_by").GetString());
        Assert.Equal("KS-123456", primary.GetProperty("licence_number").GetString());

        var refused = await SendAsync(HttpMethod.Put, $"/api/v1/admin/reservations/{ids.Reservation}/status", ids.Owner, new { status = "active" });
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Equal("Drivers are not cleared for pick-up: licence_too_recent, under_minimum_age", refused.Body.GetProperty("error").GetString());

        // Corrected documents pass; a second primary driver is refused.
        var primaryPath = $"{drivers}/{primary.GetProperty("id").GetString()}";
        var (updated, fixedBody) = await SendAsync(HttpMethod.Put, primaryPath, ids.Owner, Driver(isPrimary: true, bornYearsAgo: 30, licenceYears: 5));
        Assert.Equal(HttpStatusCode.OK, updated);
        Assert.Equal("passed", fixedBody.GetProperty("driver").GetProperty("check_result").GetString());
        var second = await SendAsync(HttpMethod.Post, drivers, ids.Owner, Driver(isPrimary: true, bornYearsAgo: 40, licenceYears: 10));
        Assert.Equal(HttpStatusCode.Conflict, second.Status);
        Assert.Equal("primary_driver_exists", second.Body.GetProperty("code").GetString());

        // An additional driver whose licence ends before the return holds the keys back too.
        var (_, additional) = await SendAsync(HttpMethod.Post, drivers, ids.Owner,
            Driver(isPrimary: false, bornYearsAgo: 35, licenceYears: 10, licenceExpires: DateTime.UtcNow.AddDays(1)));
        Assert.Equal(["licence_expires_before_return"], Strings(additional.GetProperty("driver").GetProperty("check_failures")));
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(HttpMethod.Put, $"/api/v1/admin/reservations/{ids.Reservation}/status", ids.Owner, new { status = "active" })).Status);

        var additionalPath = $"{drivers}/{additional.GetProperty("driver").GetProperty("id").GetString()}";
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Delete, additionalPath, ids.Owner)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Delete, additionalPath, ids.Owner)).Status);

        (_, list) = await SendAsync(HttpMethod.Get, drivers, ids.Owner);
        Assert.True(list.GetProperty("ready_for_pickup").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, $"/api/v1/admin/reservations/{ids.Reservation}/status", ids.Owner, new { status = "active" })).Status);
    }

    [Fact]
    public async Task Every_view_and_change_is_audited_without_the_document_numbers()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        var ids = world.Ids;
        var drivers = $"/api/v1/admin/reservations/{ids.Reservation}/drivers";

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, drivers, ids.Owner)).Status);
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(HttpMethod.Post, drivers, ids.Owner, Driver(isPrimary: true, bornYearsAgo: 30, licenceYears: 5))).Status);

        await using var db = await api.OpenDatabaseAsync();
        var rows = (await db.QueryAsync<(string Method, string Action, string? Summary, string UserId)>("""
            SELECT method, action, change_summary, user_id FROM admin_audit_log
            WHERE tenant_id = @Tenant AND target_id = @Reservation ORDER BY id
            """, new { ids.Tenant, ids.Reservation })).ToList();

        Assert.Equal(["GET", "POST"], rows.Select(row => row.Method));
        Assert.All(rows, row => Assert.Equal(ids.Owner, row.UserId));
        Assert.Equal("get /api/v1/admin/reservations/:id/drivers", rows[0].Action);
        Assert.Contains("\"check_result\"", rows[1].Summary, StringComparison.Ordinal);
        Assert.DoesNotContain("KS-123456", rows[1].Summary, StringComparison.Ordinal);
        Assert.DoesNotContain("Arta", rows[1].Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Staff_without_the_document_permissions_cannot_see_or_record_drivers()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        var ids = world.Ids;
        await using var db = await api.OpenDatabaseAsync();
        var agent = await AddStaffAsync(db, ids.Tenant, "reservation_agent");
        try
        {
            var drivers = $"/api/v1/admin/reservations/{ids.Reservation}/drivers";

            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Get, drivers, agent)).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Post, drivers, agent, Driver(isPrimary: true, bornYearsAgo: 30, licenceYears: 5))).Status);
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM rental_drivers WHERE tenant_id = @Tenant AND reservation_id = @Reservation", new { ids.Tenant, ids.Reservation }));

            // The agent may still hand over keys once an owner has cleared the drivers.
            Assert.Equal(HttpStatusCode.Created, (await SendAsync(HttpMethod.Post, drivers, ids.Owner, Driver(isPrimary: true, bornYearsAgo: 30, licenceYears: 5))).Status);
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, $"/api/v1/admin/reservations/{ids.Reservation}/status", agent, new { status = "active" })).Status);
        }
        finally
        {
            // The world removes its own tenant's rows; the agent's account is global.
            await db.ExecuteAsync(
                "DELETE FROM admin_audit_log WHERE user_id = @agent; DELETE FROM tenant_memberships WHERE user_id = @agent; DELETE FROM users WHERE id = @agent",
                new { agent });
        }
    }

    [Fact]
    public async Task A_bad_driver_is_refused_and_nothing_is_stored()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        var ids = world.Ids;
        var body = Driver(isPrimary: true, bornYearsAgo: 30, licenceYears: 5);
        body["licence_country"] = "Kosovo";

        var (status, error) = await SendAsync(HttpMethod.Post, $"/api/v1/admin/reservations/{ids.Reservation}/drivers", ids.Owner, body);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("licence_country must be text of 1 to 2 characters", error.GetProperty("error").GetString());
        await using var db = await api.OpenDatabaseAsync();
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM rental_drivers WHERE tenant_id = @Tenant AND reservation_id = @Reservation", new { ids.Tenant, ids.Reservation }));
    }

    [Fact]
    public async Task Documents_are_removed_a_year_after_the_rental_closes_unless_held()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        var ids = world.Ids;
        var drivers = $"/api/v1/admin/reservations/{ids.CompletedReservation}/drivers";
        var (_, kept) = await SendAsync(HttpMethod.Post, drivers, ids.Owner, Driver(isPrimary: true, bornYearsAgo: 30, licenceYears: 5));
        var (_, removed) = await SendAsync(HttpMethod.Post, drivers, ids.Owner, Driver(isPrimary: false, bornYearsAgo: 40, licenceYears: 5));
        var keptId = kept.GetProperty("driver").GetProperty("id").GetString()!;
        var removedId = removed.GetProperty("driver").GetProperty("id").GetString()!;

        var (held, holdBody) = await SendAsync(HttpMethod.Put, $"{drivers}/{keptId}/retention-hold", ids.Owner, new { retention_hold = true });
        Assert.Equal(HttpStatusCode.OK, held);
        Assert.True(holdBody.GetProperty("driver").GetProperty("retention_hold").GetBoolean());

        // The rental closed days ago: nothing of it is due at the one-year cut-off. Once it is moved
        // two years back, the unheld driver is. Only this tenant's rental is aged, and the purge runs
        // with the job's real cut-off, so parallel tests' rows (the matrix snapshots them) stay put.
        await PurgeAsync();
        await using (var db = await api.OpenDatabaseAsync())
        {
            Assert.Equal(0, await db.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM rental_drivers WHERE tenant_id = @Tenant AND purged_at IS NOT NULL", new { ids.Tenant }));
        }
        await AgeAsync(ids.Tenant, ids.CompletedReservation, status: null);
        await PurgeAsync();

        var (_, list) = await SendAsync(HttpMethod.Get, drivers, ids.Owner);
        var byId = list.GetProperty("drivers").EnumerateArray().ToDictionary(d => d.GetProperty("id").GetString()!);
        Assert.Equal("KS-123456", byId[keptId].GetProperty("licence_number").GetString());
        Assert.Equal(JsonValueKind.Null, byId[removedId].GetProperty("licence_number").ValueKind);
        Assert.Equal(JsonValueKind.Null, byId[removedId].GetProperty("full_name").ValueKind);
        Assert.NotEqual(JsonValueKind.Null, byId[removedId].GetProperty("purged_at").ValueKind);
        Assert.Equal("passed", byId[removedId].GetProperty("check_result").GetString());

        // Removed documents are not filled in again: the driver is recorded anew.
        var refill = await SendAsync(HttpMethod.Put, $"{drivers}/{removedId}", ids.Owner, Driver(isPrimary: false, bornYearsAgo: 40, licenceYears: 5));
        Assert.Equal(HttpStatusCode.Conflict, refill.Status);
        Assert.Equal("documents_removed", refill.Body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task A_cancelled_rental_counts_from_when_it_closed_not_from_its_planned_return()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        var ids = world.Ids;
        var drivers = $"/api/v1/admin/reservations/{ids.Reservation}/drivers";
        var (_, added) = await SendAsync(HttpMethod.Post, drivers, ids.Owner, Driver(isPrimary: true, bornYearsAgo: 30, licenceYears: 5));
        var driverId = added.GetProperty("driver").GetProperty("id").GetString()!;
        // Cancelled two years ago, yet its planned return is still three days away.
        await AgeAsync(ids.Tenant, ids.Reservation, status: "cancelled");
        await PurgeAsync();

        var (_, list) = await SendAsync(HttpMethod.Get, drivers, ids.Owner);
        var driver = list.GetProperty("drivers").EnumerateArray().Single(d => d.GetProperty("id").GetString() == driverId);
        Assert.Equal(JsonValueKind.Null, driver.GetProperty("licence_number").ValueKind);
        Assert.NotEqual(JsonValueKind.Null, driver.GetProperty("purged_at").ValueKind);
    }

    /// <summary>Runs the retention job's purge with its real cut-off, one year ago.</summary>
    private async Task<int> PurgeAsync()
    {
        await using var scope = api.Services.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IRentalDriverRepository>();
        return await repository.PurgeExpiredAsync(DateTime.UtcNow.AddDays(-365), Cancel);
    }

    /// <summary>Moves one rental of this test's own tenant two years back, optionally closing it.</summary>
    private async Task AgeAsync(string tenantId, string reservationId, string? status)
    {
        await using var db = await api.OpenDatabaseAsync();
        await db.ExecuteAsync(
            """
            UPDATE reservations
            SET status = COALESCE(@status, status),
                dropoff_date = IF(@status IS NULL, DATE_SUB(dropoff_date, INTERVAL 2 YEAR), dropoff_date),
                pickup_date = IF(@status IS NULL, DATE_SUB(pickup_date, INTERVAL 2 YEAR), pickup_date),
                updated_at = UTC_TIMESTAMP() - INTERVAL 2 YEAR
            WHERE tenant_id = @tenantId AND id = @reservationId
            """,
            new { status, tenantId, reservationId });
    }

    private static Dictionary<string, object> Driver(bool isPrimary, int bornYearsAgo, int licenceYears, DateTime? licenceExpires = null)
    {
        var today = DateTime.UtcNow.Date;
        return new Dictionary<string, object>
        {
            ["is_primary"] = isPrimary,
            ["full_name"] = "Arta Krasniqi",
            ["date_of_birth"] = Day(today.AddYears(-bornYearsAgo)),
            ["licence_number"] = "ks-123456",
            ["licence_country"] = "XK",
            ["licence_categories"] = "B",
            ["licence_issued_on"] = Day(today.AddYears(-licenceYears)),
            ["licence_expires_on"] = Day(licenceExpires ?? today.AddYears(5)),
            ["id_document_type"] = "kosovo_id",
            ["id_document_number"] = "ID-998877",
            ["id_document_expires_on"] = Day(today.AddYears(5)),
        };
    }

    private static string Day(DateTime value) => value.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    private static List<string?> Strings(JsonElement array) => array.EnumerateArray().Select(item => item.GetString()).ToList();

    /// <summary>A second staff member of the company with one role.</summary>
    private static async Task<string> AddStaffAsync(MySqlConnector.MySqlConnection db, string tenantId, string role)
    {
        var user = Guid.NewGuid().ToString();
        var membership = Guid.NewGuid().ToString();
        await db.ExecuteAsync("""
            INSERT INTO users (id, email, password_hash, first_name, last_name) VALUES (@user, @email, 'x', 'Agent', 'Tester');
            INSERT INTO tenant_memberships (id, tenant_id, user_id, status) VALUES (@membership, @tenantId, @user, 'active');
            INSERT INTO membership_role_assignments (tenant_id, membership_id, role_key) VALUES (@tenantId, @membership, @role);
            """, new { user, email = $"agent-{user[..8]}@example.test", membership, tenantId, role });
        return user;
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(HttpMethod method, string path, string userId, object? body = null)
    {
        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", TestData.AccessToken(userId));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        using var response = await api.CreateClient().SendAsync(request, Cancel);
        var text = await response.Content.ReadAsStringAsync(Cancel);
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }
}
