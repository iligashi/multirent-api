using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Dapper;
using MySqlConnector;
using NexoraRent.Core.Platform;

namespace NexoraRent.IntegrationTests;

/// <summary>Granting and revoking platform roles (ADR 9): who may, to whom, and what each change leaves behind.</summary>
[Collection(PlatformOwnerTests.Name)]
public class PlatformStaffApiTests(ApiFixture api)
{
    private const string PasswordHash = "$2a$12$PSPRUFzAiMBKknv4s/E7oO6mniEytDIPCmM/hxiNHQt0sdvCdANLC";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_owner_grants_a_role_that_works_at_once_and_revokes_it_with_an_audit_row_each()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        await using var db = await api.OpenDatabaseAsync();
        var owner = await CreatePlatformUserAsync(db, PlatformRoles.Owner);
        var staff = world.Ids.Owner;
        var staffEmail = await EmailAsync(db, staff);
        await EnableMfaAsync(db, staff);
        var token = TestData.MfaToken(owner);
        try
        {
            // Before the grant the company owner has no platform access.
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Get, "/api/v1/platform/audit", TestData.MfaToken(staff))).StatusCode);

            var granted = await SendAsync(HttpMethod.Post, "/api/v1/platform/staff", token,
                new { email = staffEmail.ToUpperInvariant(), role_key = PlatformRoles.Auditor, reason = "Quarterly audit" });
            Assert.Equal(HttpStatusCode.Created, granted.StatusCode);
            Assert.Equal(staff, (await JsonAsync(granted)).GetProperty("grant").GetProperty("user_id").GetString());

            Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, "/api/v1/platform/audit", TestData.MfaToken(staff))).StatusCode);

            // The list shows the person, the role, who granted it and their second factor.
            var list = await JsonAsync(await SendAsync(HttpMethod.Get, "/api/v1/platform/staff", token));
            var member = list.GetProperty("staff").EnumerateArray().Single(item => item.GetProperty("user_id").GetString() == staff);
            Assert.True(member.GetProperty("mfa_enabled").GetBoolean());
            var role = Assert.Single(member.GetProperty("roles").EnumerateArray());
            Assert.Equal(PlatformRoles.Auditor, role.GetProperty("role_key").GetString());
            Assert.Equal(await EmailAsync(db, owner), role.GetProperty("granted_by_email").GetString());
            Assert.Contains(list.GetProperty("roles").EnumerateArray(), item =>
                item.GetProperty("key").GetString() == PlatformRoles.Auditor
                && item.GetProperty("permissions").EnumerateArray().Any(p => p.GetString() == PlatformPermissions.AuditRead));

            var revoked = await SendAsync(HttpMethod.Post, $"/api/v1/platform/staff/{staff}/revoke", token,
                new { role_key = PlatformRoles.Auditor, reason = "Audit finished" });
            Assert.Equal(HttpStatusCode.OK, revoked.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Get, "/api/v1/platform/audit", TestData.MfaToken(staff))).StatusCode);

            var audit = (await db.QueryAsync<(string Action, string Actor, string Reason, string Summary)>("""
                SELECT action, actor_user_id, reason, change_summary FROM platform_audit_events
                WHERE target_id = @staff ORDER BY id
                """, new { staff })).ToList();
            Assert.Equal([PlatformStaffAudit.Grant, PlatformStaffAudit.Revoke], audit.Select(row => row.Action));
            Assert.All(audit, row => Assert.Equal(owner, row.Actor));
            Assert.Equal(["Quarterly audit", "Audit finished"], audit.Select(row => row.Reason));
            Assert.Contains(PlatformRoles.Auditor, audit[0].Summary, StringComparison.Ordinal);
        }
        finally
        {
            await CleanUpAsync(db, owner, staff);
        }
    }

    [Fact]
    public async Task Grants_are_refused_without_a_second_factor_to_non_staff_twice_or_to_oneself()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        await using var db = await api.OpenDatabaseAsync();
        var owner = await CreatePlatformUserAsync(db, PlatformRoles.Owner);
        var staff = world.Ids.Owner;
        var staffEmail = await EmailAsync(db, staff);
        var token = TestData.MfaToken(owner);
        var grant = (string email, string role) => SendAsync(HttpMethod.Post, "/api/v1/platform/staff", token, new { email, role_key = role, reason = "Needed" });
        try
        {
            var noMfa = await grant(staffEmail, PlatformRoles.Support);
            Assert.Equal(HttpStatusCode.Conflict, noMfa.StatusCode);
            Assert.Equal("mfa_not_enabled", (await JsonAsync(noMfa)).GetProperty("code").GetString());

            // An unknown email and a customer's account get the same answer.
            Assert.Equal(HttpStatusCode.NotFound, (await grant("nobody-here@example.test", PlatformRoles.Support)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await grant(world.Ids.CustomerEmail, PlatformRoles.Support)).StatusCode);

            await EnableMfaAsync(db, staff);
            Assert.Equal(HttpStatusCode.Created, (await grant(staffEmail, PlatformRoles.Support)).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await grant(staffEmail, PlatformRoles.Support)).StatusCode);

            // Nobody changes their own roles, either way.
            Assert.Equal(HttpStatusCode.Forbidden, (await grant(await EmailAsync(db, owner), PlatformRoles.Auditor)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Post, $"/api/v1/platform/staff/{owner}/revoke", token,
                new { role_key = PlatformRoles.Owner, reason = "Leaving" })).StatusCode);

            // A role the person does not hold, an unknown role, and no reason.
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Post, $"/api/v1/platform/staff/{staff}/revoke", token,
                new { role_key = PlatformRoles.Sales, reason = "Not theirs" })).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await grant(staffEmail, "platform_god")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Post, "/api/v1/platform/staff", token,
                new { email = staffEmail, role_key = PlatformRoles.Sales })).StatusCode);

            Assert.Single(await db.QueryAsync<string>(
                "SELECT role_key FROM platform_staff_assignments WHERE user_id = @staff", new { staff }));
        }
        finally
        {
            await CleanUpAsync(db, owner, staff);
        }
    }

    [Fact]
    public async Task Revoking_a_role_ends_the_support_sessions_it_allowed()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        await using var db = await api.OpenDatabaseAsync();
        var owner = await CreatePlatformUserAsync(db, PlatformRoles.Owner);
        var security = await CreatePlatformUserAsync(db, PlatformRoles.Security);
        await db.ExecuteAsync("INSERT INTO platform_staff_assignments (user_id, role_key) VALUES (@security, @sre)", new { security, sre = PlatformRoles.Sre });
        var write = Guid.NewGuid().ToString();
        var read = Guid.NewGuid().ToString();
        await db.ExecuteAsync("""
            INSERT INTO platform_support_sessions (id, tenant_id, actor_user_id, mode, reason, started_at, expires_at)
            VALUES (@write, @tenant, @security, 'write', 'Fix booking', UTC_TIMESTAMP(), UTC_TIMESTAMP() + INTERVAL 30 MINUTE),
                   (@read, @tenant, @security, 'read', 'Look at fleet', UTC_TIMESTAMP(), UTC_TIMESTAMP() + INTERVAL 30 MINUTE)
            """, new { write, read, tenant = world.Ids.Tenant, security });
        try
        {
            // Security grants write sessions; SRE still grants read ones, so only the write session ends.
            var revoked = await SendAsync(HttpMethod.Post, $"/api/v1/platform/staff/{security}/revoke", TestData.MfaToken(owner),
                new { role_key = PlatformRoles.Security, reason = "Changed team" });
            Assert.Equal(HttpStatusCode.OK, revoked.StatusCode);
            Assert.Equal(1, (await JsonAsync(revoked)).GetProperty("ended_support_sessions").GetInt32());

            var ended = (await db.QueryAsync<(string Id, DateTime? EndedAt)>(
                "SELECT id, ended_at FROM platform_support_sessions WHERE id IN @ids", new { ids = new[] { write, read } }))
                .ToDictionary(row => row.Id, row => row.EndedAt);
            Assert.NotNull(ended[write]);
            Assert.Null(ended[read]);
            Assert.Equal(1, await db.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM platform_audit_events WHERE action = 'support_session.end' AND support_session_id = @write AND actor_user_id = @owner",
                new { write, owner }));
        }
        finally
        {
            await db.ExecuteAsync("DELETE FROM platform_audit_events WHERE target_tenant_id = @tenant", new { tenant = world.Ids.Tenant });
            await db.ExecuteAsync("DELETE FROM platform_support_sessions WHERE tenant_id = @tenant", new { tenant = world.Ids.Tenant });
            await CleanUpAsync(db, owner, security);
        }
    }

    [Fact]
    public async Task Only_platform_owners_with_a_second_factor_see_or_change_platform_staff()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        await using var db = await api.OpenDatabaseAsync();
        var owner = await CreatePlatformUserAsync(db, PlatformRoles.Owner);
        var security = await CreatePlatformUserAsync(db, PlatformRoles.Security);
        var staffEmail = await EmailAsync(db, world.Ids.Owner);
        try
        {
            var requests = new (HttpMethod Method, string Path, object? Body)[]
            {
                (HttpMethod.Get, "/api/v1/platform/staff", null),
                (HttpMethod.Post, "/api/v1/platform/staff", new { email = staffEmail, role_key = PlatformRoles.Owner, reason = "Take over" }),
                (HttpMethod.Post, $"/api/v1/platform/staff/{owner}/revoke", new { role_key = PlatformRoles.Owner, reason = "Take over" }),
            };
            foreach (var (method, path, body) in requests)
            {
                Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(method, path, TestData.MfaToken(security), body)).StatusCode);
                Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(method, path, TestData.AccessToken(owner), body)).StatusCode);
                Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(method, path, TestData.MfaToken(world.Ids.Owner), body)).StatusCode);
                Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(method, path, TestData.CustomerToken(TestData.CustomerId), body)).StatusCode);
                Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(method, path, token: null, body)).StatusCode);
            }

            Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, "/api/v1/platform/staff", TestData.MfaToken(owner))).StatusCode);
            Assert.Empty(await db.QueryAsync<string>(
                "SELECT role_key FROM platform_staff_assignments WHERE user_id = @user", new { user = world.Ids.Owner }));
        }
        finally
        {
            await CleanUpAsync(db, owner, security);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? token, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        }

        return await api.CreateClient().SendAsync(request, Cancel);
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync(Cancel)).RootElement;

    private static async Task<string> EmailAsync(MySqlConnection db, string userId) =>
        (await db.ExecuteScalarAsync<string>("SELECT email FROM users WHERE id = @userId", new { userId }))!;

    private static async Task EnableMfaAsync(MySqlConnection db, string userId) =>
        await db.ExecuteAsync(
            "INSERT INTO staff_mfa (user_id, secret_sealed, enabled_at) VALUES (@userId, 'sealed', UTC_TIMESTAMP())",
            new { userId });

    private static async Task<string> CreatePlatformUserAsync(MySqlConnection db, string role)
    {
        var id = Guid.NewGuid().ToString();
        await db.ExecuteAsync("""
            INSERT INTO users (id, email, password_hash, first_name, last_name) VALUES (@id, @email, @hash, 'Platform', 'Staff');
            INSERT INTO platform_staff_assignments (user_id, role_key) VALUES (@id, @role);
            """, new { id, email = $"platform-{id[..8]}@example.test", hash = PasswordHash, role });
        return id;
    }

    /// <summary>The platform users are deleted; the company owner goes with its <see cref="TenantWorld"/>.</summary>
    private static async Task CleanUpAsync(MySqlConnection db, string platformUser, string other) =>
        await db.ExecuteAsync("""
            DELETE FROM platform_audit_events WHERE actor_user_id IN (@platformUser, @other) OR target_id IN (@platformUser, @other);
            DELETE FROM platform_staff_assignments WHERE user_id IN (@platformUser, @other);
            DELETE FROM staff_mfa WHERE user_id = @other;
            DELETE FROM users WHERE id = @platformUser OR (id = @other AND email LIKE 'platform-%');
            """, new { platformUser, other });
}
