using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Dapper;
using MySqlConnector;
using NexoraRent.Core.Platform;

namespace NexoraRent.IntegrationTests;

/// <summary>The platform audit viewer (ADR 9): who may read it, and that its filters filter.</summary>
[Collection(PlatformOwnerTests.Name)]
public class PlatformAuditApiTests(ApiFixture api)
{
    private const string PasswordHash = "$2a$12$PSPRUFzAiMBKknv4s/E7oO6mniEytDIPCmM/hxiNHQt0sdvCdANLC";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Auditors_read_the_log_filtered_by_company_person_session_and_day()
    {
        await using var first = await TenantWorld.CreateAsync(api);
        await using var second = await TenantWorld.CreateAsync(api);
        await using var db = await api.OpenDatabaseAsync();
        var auditor = await CreateUserAsync(db, PlatformRoles.Auditor);
        var actor = await CreateUserAsync(db, PlatformRoles.Security);
        var session = Guid.NewGuid().ToString();
        var a = first.Ids.Tenant;
        try
        {
            // Written in UTC, as the API reads them.
            await db.ExecuteAsync("""
                SET time_zone = '+00:00';
                INSERT INTO platform_audit_events (actor_user_id, action, target_tenant_id, target_id, reason, change_summary, created_at)
                  VALUES (@actor, 'tenant.suspend', @a, @a, 'Unpaid invoices', '{"from":"active","to":"suspended"}', '2026-01-10 12:00:00');
                INSERT INTO platform_audit_events (actor_user_id, action, target_tenant_id, target_id, support_session_id, method, path, status_code, created_at)
                  VALUES (@actor, 'support_session.request', @a, @session, @session, 'GET', '/api/v1/admin/cars', 200, '2026-01-11 09:00:00'),
                         (@actor, 'support_session.request', @a, @session, @session, 'PUT', '/api/v1/admin/cars/x', 403, '2026-01-11 09:01:00');
                INSERT INTO platform_audit_events (actor_user_id, action, target_tenant_id, target_id, support_session_id, reason, created_at)
                  VALUES (@actor, 'support_session.open', @a, @session, @session, 'Booking missing', '2026-01-11 08:59:00');
                INSERT INTO platform_audit_events (actor_user_id, action, target_tenant_id, target_id, created_at)
                  VALUES (@actor, 'tenant.create', @b, @b, '2026-01-12 10:00:00');
                """, new { actor, a, b = second.Ids.Tenant, session });
            var token = TestData.MfaToken(auditor);

            // A company's events, newest first, without the requests made inside sessions.
            var company = await ListAsync(token, $"tenant_id={a}");
            Assert.Equal(["support_session.open", "tenant.suspend"], Actions(company));
            var suspend = company.GetProperty("events")[1];
            Assert.Equal("Unpaid invoices", suspend.GetProperty("reason").GetString());
            Assert.Equal("suspended", suspend.GetProperty("change_summary").GetProperty("to").GetString());
            Assert.Equal(actor, suspend.GetProperty("actor").GetProperty("id").GetString());
            Assert.Equal(a, suspend.GetProperty("tenant").GetProperty("id").GetString());
            Assert.Equal(new DateTime(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc), suspend.GetProperty("created_at").GetDateTime().ToUniversalTime());

            // One session: its opening and every request, with method, path and status.
            var inSession = await ListAsync(token, $"support_session_id={session}");
            Assert.Equal(["support_session.open", "support_session.request", "support_session.request"], Actions(inSession));
            Assert.Equal(403, inSession.GetProperty("events")[1].GetProperty("status_code").GetInt32());
            Assert.Equal(2, (await ListAsync(token, $"tenant_id={a}&requests=only")).GetProperty("pagination").GetProperty("total").GetInt32());

            // One day, one action, one person, and paging.
            Assert.Equal(["support_session.open"], Actions(await ListAsync(token, $"tenant_id={a}&from=2026-01-11&to=2026-01-11")));
            Assert.Equal(["tenant.create"], Actions(await ListAsync(token, $"actor_user_id={actor}&action=tenant.create")));
            var paged = await ListAsync(token, $"actor_user_id={actor}&limit=1&page=2");
            Assert.Equal(["support_session.open"], Actions(paged));
            Assert.Equal(3, paged.GetProperty("pagination").GetProperty("total").GetInt32());
            Assert.Equal(3, paged.GetProperty("pagination").GetProperty("pages").GetInt32());

            // A filter that cannot be read is refused, never ignored.
            Assert.Equal(HttpStatusCode.BadRequest, (await GetAsync(token, "/api/v1/platform/audit?tenant_id=nope")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await GetAsync(token, "/api/v1/platform/audit?from=2026-02-01&to=2026-01-01")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await GetAsync(token, "/api/v1/platform/audit?requests=all")).StatusCode);

            // What the log can be filtered by.
            var filters = JsonDocument.Parse(await (await GetAsync(token, "/api/v1/platform/audit/filters")).Content.ReadAsStringAsync(Cancel)).RootElement;
            Assert.Contains("tenant.suspend", filters.GetProperty("actions").EnumerateArray().Select(item => item.GetString()));
            Assert.Contains(actor, filters.GetProperty("actors").EnumerateArray().Select(item => item.GetProperty("id").GetString()));
        }
        finally
        {
            await db.ExecuteAsync(
                "DELETE FROM platform_audit_events WHERE target_tenant_id IN @tenants",
                new { tenants = new[] { a, second.Ids.Tenant } });
            await DeleteUserAsync(db, auditor);
            await DeleteUserAsync(db, actor);
        }
    }

    [Fact]
    public async Task Only_platform_audit_readers_with_a_second_factor_read_the_log()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        await using var db = await api.OpenDatabaseAsync();
        var sales = await CreateUserAsync(db, PlatformRoles.Sales);
        var auditor = await CreateUserAsync(db, PlatformRoles.Auditor);
        try
        {
            foreach (var path in new[] { "/api/v1/platform/audit", "/api/v1/platform/audit/filters" })
            {
                Assert.Equal(HttpStatusCode.OK, (await GetAsync(TestData.MfaToken(auditor), path)).StatusCode);
                Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync(TestData.MfaToken(sales), path)).StatusCode);
                Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync(TestData.AccessToken(auditor), path)).StatusCode);
                Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync(TestData.MfaToken(world.Ids.Owner), path)).StatusCode);
                Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync(TestData.CustomerToken(TestData.CustomerId), path)).StatusCode);
                Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync(token: null, path)).StatusCode);
            }
        }
        finally
        {
            await DeleteUserAsync(db, sales);
            await DeleteUserAsync(db, auditor);
        }
    }

    private static List<string> Actions(JsonElement body) =>
        body.GetProperty("events").EnumerateArray().Select(item => item.GetProperty("action").GetString()!).ToList();

    private async Task<JsonElement> ListAsync(string token, string query)
    {
        var response = await GetAsync(token, $"/api/v1/platform/audit?{query}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(Cancel)).RootElement;
    }

    private async Task<HttpResponseMessage> GetAsync(string? token, string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return await api.CreateClient().SendAsync(request, Cancel);
    }

    private static async Task<string> CreateUserAsync(MySqlConnection db, string role)
    {
        var id = Guid.NewGuid().ToString();
        await db.ExecuteAsync("""
            INSERT INTO users (id, email, password_hash, first_name, last_name) VALUES (@id, @email, @hash, 'Audit', 'Tester');
            INSERT INTO platform_staff_assignments (user_id, role_key) VALUES (@id, @role);
            """, new { id, email = $"audit-{id[..8]}@example.test", hash = PasswordHash, role });
        return id;
    }

    private static async Task DeleteUserAsync(MySqlConnection db, string userId) =>
        await db.ExecuteAsync("""
            DELETE FROM platform_audit_events WHERE actor_user_id = @userId;
            DELETE FROM platform_staff_assignments WHERE user_id = @userId;
            DELETE FROM users WHERE id = @userId;
            """, new { userId });
}
