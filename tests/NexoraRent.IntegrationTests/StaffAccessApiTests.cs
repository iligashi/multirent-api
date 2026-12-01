using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Dapper;
using MySqlConnector;
using NexoraRent.Core.Tenancy;

namespace NexoraRent.IntegrationTests;

/// <summary>
/// How a staff request finds its tenant and permissions (docs/adr/0005, 0006). Each test uses a
/// user and, where needed, a second tenant of its own, removed again at the end, so requests of the
/// seeded owner and staff in other tests are never affected.
/// </summary>
public class StaffAccessApiTests(ApiFixture api)
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_user_without_a_membership_is_refused()
    {
        await using var db = await api.OpenDatabaseAsync();
        var userId = await CreateUserAsync(db, "staff");

        var response = await GetDashboardAsync(userId);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("Admin access required", await ErrorAsync(response));
    }

    [Fact]
    public async Task Access_follows_the_membership_status_on_every_request()
    {
        await using var db = await api.OpenDatabaseAsync();
        var userId = await CreateUserAsync(db, "staff");
        var membershipId = await AddMembershipAsync(db, userId, await InitialTenantAsync(db), TenantRoles.LegacyOperationsStaff);

        Assert.Equal(HttpStatusCode.OK, (await GetDashboardAsync(userId)).StatusCode);

        await db.ExecuteAsync("UPDATE tenant_memberships SET status = 'suspended' WHERE id = @membershipId", new { membershipId });
        Assert.Equal(HttpStatusCode.Forbidden, (await GetDashboardAsync(userId)).StatusCode);

        await db.ExecuteAsync("UPDATE tenant_memberships SET status = 'active' WHERE id = @membershipId", new { membershipId });
        Assert.Equal(HttpStatusCode.OK, (await GetDashboardAsync(userId)).StatusCode);
    }

    [Fact]
    public async Task Permissions_come_from_the_membership_roles_not_from_users_role()
    {
        await using var db = await api.OpenDatabaseAsync();
        // users.role says customer, the membership says content editor.
        var userId = await CreateUserAsync(db, "customer");
        await AddMembershipAsync(db, userId, await InitialTenantAsync(db), TenantRoles.ContentEditor);

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, "/api/v1/admin/blog", userId)).StatusCode);

        var refused = await GetDashboardAsync(userId);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal("Admin access required", await ErrorAsync(refused));

        var write = await SendAsync(HttpMethod.Put, "/api/v1/admin/settings", userId, """{"company_phone":"+383 44 000 000"}""");
        Assert.Equal(HttpStatusCode.Forbidden, write.StatusCode);
        Assert.Equal("Manager access required", await ErrorAsync(write));
    }

    [Fact]
    public async Task With_two_companies_the_header_chooses_and_must_name_one_of_them()
    {
        await using var db = await api.OpenDatabaseAsync();
        var userId = await CreateUserAsync(db, "staff");
        var initial = await InitialTenantAsync(db);
        var second = await CreateTenantAsync(db, "active");
        var stranger = await CreateTenantAsync(db, "active");
        try
        {
            await AddMembershipAsync(db, userId, initial, TenantRoles.Auditor);
            await AddMembershipAsync(db, userId, second, TenantRoles.Auditor);

            var unchosen = await GetDashboardAsync(userId);
            Assert.Equal(HttpStatusCode.BadRequest, unchosen.StatusCode);
            Assert.Equal("Choose a company with the X-Tenant-Id header", await ErrorAsync(unchosen));

            Assert.Equal(HttpStatusCode.OK, (await GetDashboardAsync(userId, initial)).StatusCode);

            // A real membership, but repositories do not filter by tenant yet: only the tenant
            // that owns the existing data may be used, or the second company would see its rows.
            var notYet = await GetDashboardAsync(userId, second);
            Assert.Equal(HttpStatusCode.Forbidden, notYet.StatusCode);
            Assert.Equal("This company is not available yet", await ErrorAsync(notYet));

            // A tenant the user is not a member of, or that does not exist.
            Assert.Equal(HttpStatusCode.Forbidden, (await GetDashboardAsync(userId, stranger)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await GetDashboardAsync(userId, Guid.NewGuid().ToString())).StatusCode);
        }
        finally
        {
            await DeleteTenantsAsync(db, second, stranger);
        }
    }

    [Fact]
    public async Task A_suspended_company_does_not_count_and_a_trial_company_does()
    {
        await using var db = await api.OpenDatabaseAsync();
        var userId = await CreateUserAsync(db, "staff");
        var tenant = await CreateTenantAsync(db, "suspended");
        try
        {
            await AddMembershipAsync(db, userId, await InitialTenantAsync(db), TenantRoles.Auditor);
            await AddMembershipAsync(db, userId, tenant, TenantRoles.Owner);

            // The suspended company's membership is ignored, so the one left is used without a header.
            Assert.Equal(HttpStatusCode.OK, (await GetDashboardAsync(userId)).StatusCode);
            Assert.Equal("Admin access required", await ErrorAsync(await GetDashboardAsync(userId, tenant)));

            // A trial company counts: now there are two to choose from.
            await db.ExecuteAsync("UPDATE tenants SET status = 'trial' WHERE id = @tenant", new { tenant });
            Assert.Equal(HttpStatusCode.BadRequest, (await GetDashboardAsync(userId)).StatusCode);
        }
        finally
        {
            await DeleteTenantsAsync(db, tenant);
        }
    }

    [Fact]
    public async Task Admin_writes_are_audited_with_their_tenant()
    {
        await using var db = await api.OpenDatabaseAsync();
        var userId = await CreateUserAsync(db, "staff");
        var tenant = await InitialTenantAsync(db);
        await AddMembershipAsync(db, userId, tenant, TenantRoles.LegacyOperationsStaff);
        var messageId = Guid.NewGuid().ToString();
        await db.ExecuteAsync(
            "INSERT INTO contact_messages (id, tenant_id, name, email, message) VALUES (@messageId, @tenant, 'Audit', 'audit@example.test', 'hello')",
            new { messageId, tenant });
        try
        {
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, $"/api/v1/admin/messages/{messageId}/read", userId)).StatusCode);

            Assert.Equal(tenant, await db.ExecuteScalarAsync<string>(
                "SELECT tenant_id FROM admin_audit_log WHERE user_id = @userId AND target_id = @messageId", new { userId, messageId }));
        }
        finally
        {
            await db.ExecuteAsync("DELETE FROM contact_messages WHERE id = @messageId", new { messageId });
        }
    }

    private Task<HttpResponseMessage> GetDashboardAsync(string userId, string? tenantId = null) =>
        SendAsync(HttpMethod.Get, "/api/v1/admin/dashboard", userId, tenantId: tenantId);

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string userId, string? json = null, string? tenantId = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", TestData.AccessToken(userId));
        if (tenantId is not null)
        {
            request.Headers.Add("X-Tenant-Id", tenantId);
        }

        if (json is not null)
        {
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        return await api.CreateClient().SendAsync(request, Cancel);
    }

    private static async Task<string?> ErrorAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync(Cancel)).RootElement.GetProperty("error").GetString();

    private static async Task<string> CreateUserAsync(MySqlConnection db, string role)
    {
        var id = Guid.NewGuid().ToString();
        await db.ExecuteAsync(
            "INSERT INTO users (id, email, password_hash, first_name, last_name, role) VALUES (@id, @email, 'x', 'Staff', 'Access', @role)",
            new { id, email = $"staff-access-{id[..8]}@example.test", role });
        return id;
    }

    private static Task<string> InitialTenantAsync(MySqlConnection db) =>
        db.ExecuteScalarAsync<string>("SELECT id FROM tenants ORDER BY created_at, id LIMIT 1")!;

    private static async Task<string> CreateTenantAsync(MySqlConnection db, string status)
    {
        var id = Guid.NewGuid().ToString();
        // Created "later" than the initial tenant even within the same second, so it never becomes
        // the first tenant (IDataTenant) or the one InitialTenantAsync picks.
        await db.ExecuteAsync(
            "INSERT INTO tenants (id, slug, name, status, created_at) VALUES (@id, @slug, 'Other company', @status, CURRENT_TIMESTAMP + INTERVAL 1 DAY)",
            new { id, slug = $"other-{id[..8]}", status });
        return id;
    }

    private static async Task<string> AddMembershipAsync(MySqlConnection db, string userId, string tenantId, string role)
    {
        var id = Guid.NewGuid().ToString();
        await db.ExecuteAsync("""
            INSERT INTO tenant_memberships (id, tenant_id, user_id, status) VALUES (@id, @tenantId, @userId, 'active');
            INSERT INTO membership_role_assignments (tenant_id, membership_id, role_key) VALUES (@tenantId, @id, @role);
            """, new { id, tenantId, userId, role });
        return id;
    }

    private static async Task DeleteTenantsAsync(MySqlConnection db, params string[] tenantIds)
    {
        foreach (var tenantId in tenantIds)
        {
            await db.ExecuteAsync("""
                DELETE FROM admin_audit_log WHERE tenant_id = @tenantId;
                DELETE FROM tenant_memberships WHERE tenant_id = @tenantId;
                DELETE FROM tenants WHERE id = @tenantId;
                """, new { tenantId });
        }
    }
}
