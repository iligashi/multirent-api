using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Dapper;
using MySqlConnector;
using NexoraRent.Core.Platform;

namespace NexoraRent.IntegrationTests;

/// <summary>
/// Support sessions of docs/adr/0009-platform-administration-and-support-access.md: platform staff
/// see a company's data only inside an open session for that company, within the session's mode,
/// and every request is recorded where the company's owner can see it.
/// </summary>
[Collection(PlatformOwnerTests.Name)]
public class SupportSessionApiTests(ApiFixture api)
{
    private const string PasswordHash = "$2a$12$PSPRUFzAiMBKknv4s/E7oO6mniEytDIPCmM/hxiNHQt0sdvCdANLC";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_read_session_opens_one_company_records_every_request_and_ends()
    {
        await using var first = await TenantWorld.CreateAsync(api);
        await using var second = await TenantWorld.CreateAsync(api);
        await using var db = await api.OpenDatabaseAsync();
        var support = await CreateUserAsync(db, PlatformRoles.Security);
        try
        {
            var token = TestData.MfaToken(support);
            var a = first.Ids;

            // A platform role alone opens no company.
            Assert.Equal(HttpStatusCode.Forbidden, (await AdminAsync(token, "/api/v1/admin/cars", tenant: a.Tenant)).StatusCode);

            // Opening needs a reason and at most an hour.
            Assert.Equal(HttpStatusCode.BadRequest, (await OpenAsync(token, a.Tenant, new { })).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await OpenAsync(token, a.Tenant, new { reason = "Look", minutes = 61 })).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await OpenAsync(token, Guid.NewGuid().ToString(), new { reason = "Look" })).StatusCode);

            var opened = await OpenAsync(token, a.Tenant, new { reason = "Customer cannot see their booking", ticket_ref = "SUP-7", minutes = 15 });
            Assert.Equal(HttpStatusCode.Created, opened.StatusCode);
            var session = (await JsonAsync(opened)).GetProperty("support_session");
            var sessionId = session.GetProperty("id").GetString()!;
            Assert.Equal("read", session.GetProperty("mode").GetString());
            Assert.Equal(a.Tenant, session.GetProperty("tenant_id").GetString());
            var minutes = (session.GetProperty("expires_at").GetDateTime() - session.GetProperty("started_at").GetDateTime()).TotalMinutes;
            Assert.InRange(minutes, 14.9, 15.1);

            // One open session per company and person.
            Assert.Equal(HttpStatusCode.Conflict, (await OpenAsync(token, a.Tenant, new { reason = "Again" })).StatusCode);
            var mine = (await JsonAsync(await SendAsync(HttpMethod.Get, "/api/v1/platform/support-sessions", token)))
                .GetProperty("support_sessions").EnumerateArray().Select(item => item.GetProperty("id").GetString());
            Assert.Contains(sessionId, mine);

            // The session opens its own company, and only that one.
            var cars = await AdminAsync(token, "/api/v1/admin/cars", session: sessionId);
            Assert.Equal(HttpStatusCode.OK, cars.StatusCode);
            var carsBody = await cars.Content.ReadAsStringAsync(Cancel);
            Assert.Contains(a.Marker, carsBody, StringComparison.Ordinal);
            Assert.DoesNotContain(second.Ids.Marker, carsBody, StringComparison.Ordinal);
            Assert.Equal(HttpStatusCode.NotFound, (await AdminAsync(token, $"/api/v1/admin/customers/{second.Ids.Customer}", session: sessionId)).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await AdminAsync(token, "/api/v1/admin/cars", tenant: a.Tenant, session: sessionId)).StatusCode);

            // The same person signed in with a password only cannot use it (ADR 10), and it is not recorded.
            var passwordOnly = await AdminAsync(TestData.AccessToken(support), "/api/v1/admin/cars", session: sessionId);
            Assert.Equal(HttpStatusCode.Forbidden, passwordOnly.StatusCode);
            Assert.Equal("mfa_required", (await JsonAsync(passwordOnly)).GetProperty("code").GetString());

            // Read mode: no writes, and never the company's own list of sessions.
            Assert.Equal(HttpStatusCode.Forbidden, (await AdminAsync(token, $"/api/v1/admin/messages/{a.Message}/read", session: sessionId, method: HttpMethod.Put)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await AdminAsync(token, "/api/v1/admin/support-sessions", session: sessionId)).StatusCode);
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT is_read FROM contact_messages WHERE id = @Message", new { a.Message }));

            // Nobody else can use the session, and a customer token never can.
            var colleague = await CreateUserAsync(db, PlatformRoles.Security);
            try
            {
                Assert.Equal(HttpStatusCode.Forbidden, (await AdminAsync(TestData.MfaToken(colleague), "/api/v1/admin/cars", session: sessionId)).StatusCode);
            }
            finally
            {
                await DeleteUserAsync(db, colleague);
            }

            Assert.Equal(HttpStatusCode.Forbidden,
                (await AdminAsync(TestData.CustomerToken(a.Customer, tenantId: a.Tenant), "/api/v1/admin/cars", session: sessionId)).StatusCode);

            // Every request in the session is a platform audit event with its status, refused ones included.
            var requests = await WaitForStatusesAsync(db, sessionId, expected: 4);
            Assert.Equal(["200", "404", "403", "403"], requests.Select(row => row.StatusCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "none"));
            Assert.All(requests, row => Assert.Equal(support, row.ActorUserId));
            Assert.Equal("GET /api/v1/admin/cars", $"{requests[0].Method} {requests[0].Path}");

            // The company's owner sees who opened it, why, and how many requests it made; the other company does not.
            var listed = (await JsonAsync(await AdminAsync(TestData.MfaToken(a.Owner), "/api/v1/admin/support-sessions", tenant: a.Tenant)))
                .GetProperty("support_sessions").EnumerateArray().Single();
            Assert.Equal(sessionId, listed.GetProperty("id").GetString());
            Assert.Equal("Customer cannot see their booking", listed.GetProperty("reason").GetString());
            Assert.Equal("SUP-7", listed.GetProperty("ticket_ref").GetString());
            Assert.StartsWith("support-", listed.GetProperty("actor_email").GetString(), StringComparison.Ordinal);
            Assert.Equal(4, listed.GetProperty("request_count").GetInt32());
            Assert.Empty((await JsonAsync(await AdminAsync(TestData.MfaToken(second.Ids.Owner), "/api/v1/admin/support-sessions", tenant: second.Ids.Tenant)))
                .GetProperty("support_sessions").EnumerateArray());

            // The whole history can be paged through.
            var paged = await JsonAsync(await AdminAsync(TestData.MfaToken(a.Owner), "/api/v1/admin/support-sessions?page=2&limit=1", tenant: a.Tenant));
            Assert.Empty(paged.GetProperty("support_sessions").EnumerateArray());
            Assert.Equal(1, paged.GetProperty("pagination").GetProperty("total").GetInt32());
            Assert.Equal(1, paged.GetProperty("pagination").GetProperty("pages").GetInt32());

            // Ending it closes it at once; it cannot be ended twice.
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, $"/api/v1/platform/support-sessions/{sessionId}/end", token)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Post, $"/api/v1/platform/support-sessions/{sessionId}/end", token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await AdminAsync(token, "/api/v1/admin/cars", session: sessionId)).StatusCode);
            Assert.Equal(["support_session.open", "support_session.end"], await db.QueryAsync<string>(
                "SELECT action FROM platform_audit_events WHERE support_session_id = @sessionId AND action <> 'support_session.request' ORDER BY id",
                new { sessionId }));
        }
        finally
        {
            await DeleteUserAsync(db, support);
            await DeleteTenantEventsAsync(db, first.Ids.Tenant, second.Ids.Tenant);
        }
    }

    [Fact]
    public async Task A_write_session_changes_data_on_the_record_and_stops_when_it_expires_or_the_company_is_suspended()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        await using var db = await api.OpenDatabaseAsync();
        var support = await CreateUserAsync(db, PlatformRoles.Security);
        var sre = await CreateUserAsync(db, PlatformRoles.Sre);
        try
        {
            var a = world.Ids;
            var token = TestData.MfaToken(support);

            // Write mode needs platform.support.write: an SRE may only read.
            Assert.Equal(HttpStatusCode.Forbidden, (await OpenAsync(TestData.MfaToken(sre), a.Tenant, new { reason = "Fix it", mode = "write" })).StatusCode);
            Assert.Equal(HttpStatusCode.Created, (await OpenAsync(TestData.MfaToken(sre), a.Tenant, new { reason = "Look only" })).StatusCode);

            var sessionId = (await JsonAsync(await OpenAsync(token, a.Tenant, new { reason = "Mark the message read", mode = "write" })))
                .GetProperty("support_session").GetProperty("id").GetString()!;

            // A write is made, and the company's own audit log says it came from the session.
            Assert.Equal(HttpStatusCode.OK, (await AdminAsync(token, $"/api/v1/admin/messages/{a.Message}/read", session: sessionId, method: HttpMethod.Put)).StatusCode);
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT is_read FROM contact_messages WHERE id = @Message", new { a.Message }));
            Assert.Equal((support, a.Tenant), await db.QuerySingleAsync<(string, string)>(
                "SELECT user_id, tenant_id FROM admin_audit_log WHERE support_session_id = @sessionId", new { sessionId }));

            // Staff and roles stay with the company's own owners.
            Assert.Equal(HttpStatusCode.Forbidden, (await AdminAsync(token, "/api/v1/admin/support-sessions", session: sessionId)).StatusCode);

            // A suspended company is closed to its sessions, and none open for it.
            await db.ExecuteAsync("UPDATE tenants SET status = 'suspended' WHERE id = @Tenant", new { a.Tenant });
            Assert.Equal(HttpStatusCode.Forbidden, (await AdminAsync(token, "/api/v1/admin/cars", session: sessionId)).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await OpenAsync(TestData.MfaToken(sre), a.Tenant, new { reason = "Again" })).StatusCode);
            await db.ExecuteAsync("UPDATE tenants SET status = 'active' WHERE id = @Tenant", new { a.Tenant });
            Assert.Equal(HttpStatusCode.OK, (await AdminAsync(token, "/api/v1/admin/cars", session: sessionId)).StatusCode);

            // Losing the platform role ends the access at once.
            await db.ExecuteAsync("DELETE FROM platform_staff_assignments WHERE user_id = @support", new { support });
            Assert.Equal(HttpStatusCode.Forbidden, (await AdminAsync(token, "/api/v1/admin/cars", session: sessionId)).StatusCode);
            await db.ExecuteAsync("INSERT INTO platform_staff_assignments (user_id, role_key) VALUES (@support, @role)", new { support, role = PlatformRoles.Security });

            // An expired session is closed, and cannot be ended any more.
            await db.ExecuteAsync("UPDATE platform_support_sessions SET expires_at = UTC_TIMESTAMP() - INTERVAL 1 MINUTE WHERE id = @sessionId", new { sessionId });
            Assert.Equal(HttpStatusCode.Forbidden, (await AdminAsync(token, "/api/v1/admin/cars", session: sessionId)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Post, $"/api/v1/platform/support-sessions/{sessionId}/end", token)).StatusCode);

            // A malformed id is refused without a lookup.
            Assert.Equal(HttpStatusCode.Forbidden, (await AdminAsync(token, "/api/v1/admin/cars", session: "not-a-session")).StatusCode);
        }
        finally
        {
            await DeleteUserAsync(db, support);
            await DeleteUserAsync(db, sre);
            await DeleteTenantEventsAsync(db, world.Ids.Tenant);
        }
    }

    [Fact]
    public async Task Users_without_a_support_permission_cannot_open_or_list_sessions()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        await using var db = await api.OpenDatabaseAsync();
        var sales = await CreateUserAsync(db, PlatformRoles.Sales);
        try
        {
            var token = TestData.MfaToken(sales);
            Assert.Equal(HttpStatusCode.Forbidden, (await OpenAsync(token, world.Ids.Tenant, new { reason = "Look" })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Get, "/api/v1/platform/support-sessions", token)).StatusCode);

            // A company's owner is not platform staff.
            Assert.Equal(HttpStatusCode.Forbidden, (await OpenAsync(TestData.MfaToken(world.Ids.Owner), world.Ids.Tenant, new { reason = "Look" })).StatusCode);
        }
        finally
        {
            await DeleteUserAsync(db, sales);
        }
    }

    [Fact]
    public async Task Driver_documents_are_hidden_from_a_read_session_and_open_to_a_write_session()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        await using var db = await api.OpenDatabaseAsync();
        var reader = await CreateUserAsync(db, PlatformRoles.Sre);
        var writer = await CreateUserAsync(db, PlatformRoles.Security);
        try
        {
            var a = world.Ids;
            var drivers = $"/api/v1/admin/reservations/{a.Reservation}/drivers";

            var readSession = (await JsonAsync(await OpenAsync(TestData.MfaToken(reader), a.Tenant, new { reason = "Look at the booking" })))
                .GetProperty("support_session").GetProperty("id").GetString()!;
            Assert.Equal(HttpStatusCode.OK, (await AdminAsync(TestData.MfaToken(reader), $"/api/v1/admin/reservations/{a.Reservation}/invoice", session: readSession)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await AdminAsync(TestData.MfaToken(reader), drivers, session: readSession)).StatusCode);

            var writeSession = (await JsonAsync(await OpenAsync(TestData.MfaToken(writer), a.Tenant, new { reason = "Check the driver's licence", mode = "write" })))
                .GetProperty("support_session").GetProperty("id").GetString()!;
            Assert.Equal(HttpStatusCode.OK, (await AdminAsync(TestData.MfaToken(writer), drivers, session: writeSession)).StatusCode);

            // The view is on the company's own audit log, marked with the session.
            Assert.Equal(1, await db.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM admin_audit_log WHERE tenant_id = @Tenant AND method = 'GET' AND support_session_id = @writeSession AND path LIKE '%/drivers'",
                new { a.Tenant, writeSession }));
        }
        finally
        {
            await DeleteUserAsync(db, reader);
            await DeleteUserAsync(db, writer);
            await DeleteTenantEventsAsync(db, world.Ids.Tenant);
        }
    }

    private Task<HttpResponseMessage> OpenAsync(string token, string tenantId, object body) =>
        SendAsync(HttpMethod.Post, $"/api/v1/platform/companies/{tenantId}/support-sessions", token, body);

    private async Task<HttpResponseMessage> AdminAsync(string token, string path, string? tenant = null, string? session = null, HttpMethod? method = null)
    {
        using var request = new HttpRequestMessage(method ?? HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (tenant is not null)
        {
            request.Headers.Add("X-Tenant-Id", tenant);
        }

        if (session is not null)
        {
            request.Headers.Add(SupportSessions.Header, session);
        }

        return await api.CreateClient().SendAsync(request, Cancel);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string token, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        }

        return await api.CreateClient().SendAsync(request, Cancel);
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync(Cancel)).RootElement;

    /// <summary>The status is written once the response is sent, so it may land just after the client has it.</summary>
    private static async Task<List<RequestRow>> WaitForStatusesAsync(MySqlConnection db, string sessionId, int expected)
    {
        for (var attempt = 0; ; attempt++)
        {
            var rows = (await db.QueryAsync<RequestRow>("""
                SELECT actor_user_id, method, path, status_code FROM platform_audit_events
                WHERE support_session_id = @sessionId AND action = 'support_session.request' ORDER BY id
                """, new { sessionId })).ToList();
            if ((rows.Count == expected && rows.TrueForAll(row => row.StatusCode is not null)) || attempt == 50)
            {
                return rows;
            }

            await Task.Delay(100, Cancel);
        }
    }

    private static async Task<string> CreateUserAsync(MySqlConnection db, string role)
    {
        var id = Guid.NewGuid().ToString();
        await db.ExecuteAsync("""
            INSERT INTO users (id, email, password_hash, first_name, last_name) VALUES (@id, @email, @hash, 'Support', 'Tester');
            INSERT INTO platform_staff_assignments (user_id, role_key) VALUES (@id, @role);
            """, new { id, email = $"support-{id[..8]}@example.test", hash = PasswordHash, role });
        return id;
    }

    private static async Task DeleteUserAsync(MySqlConnection db, string userId) =>
        await db.ExecuteAsync("""
            DELETE FROM platform_audit_events WHERE actor_user_id = @userId;
            DELETE FROM platform_support_sessions WHERE actor_user_id = @userId;
            DELETE FROM platform_staff_assignments WHERE user_id = @userId;
            DELETE FROM users WHERE id = @userId;
            """, new { userId });

    private static async Task DeleteTenantEventsAsync(MySqlConnection db, params string[] tenantIds) =>
        await db.ExecuteAsync("DELETE FROM platform_audit_events WHERE target_tenant_id IN @tenantIds", new { tenantIds });

    private sealed class RequestRow
    {
        public string? ActorUserId { get; init; }
        public string Method { get; init; } = string.Empty;
        public string Path { get; init; } = string.Empty;
        public int? StatusCode { get; init; }
    }
}
