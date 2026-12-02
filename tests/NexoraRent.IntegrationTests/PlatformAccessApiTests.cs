using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Dapper;
using MySqlConnector;
using NexoraRent.Core.Platform;
using NexoraRent.Infrastructure.Platform;

namespace NexoraRent.IntegrationTests;

/// <summary>
/// The platform area and its first owner (docs/adr/0009-platform-administration-and-support-access.md):
/// platform roles open <c>/api/v1/platform/*</c> and nothing else, tenant roles open nothing there,
/// and only the command grants the first owner.
/// </summary>
[Collection(PlatformOwnerTests.Name)]
public class PlatformAccessApiTests(ApiFixture api)
{
    private const string Password = "correct horse battery staple";
    private const string PasswordHash = "$2a$12$PSPRUFzAiMBKknv4s/E7oO6mniEytDIPCmM/hxiNHQt0sdvCdANLC";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_platform_only_user_signs_in_and_reaches_only_the_platform()
    {
        await using var db = await api.OpenDatabaseAsync();
        var (userId, email) = await CreateUserAsync(db);
        try
        {
            await GrantAsync(db, userId, PlatformRoles.Owner);

            var login = await PostAsync("/api/v1/auth/staff/login", JsonSerializer.Serialize(new { email, password = Password }));
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            var token = JsonDocument.Parse(await login.Content.ReadAsStringAsync(Cancel)).RootElement.GetProperty("accessToken").GetString()!;

            // A password alone is not enough for the platform (ADR 10), whatever the role.
            var passwordOnly = await GetAsync("/api/v1/platform/me", token);
            Assert.Equal(HttpStatusCode.Forbidden, passwordOnly.StatusCode);
            Assert.Equal("Two-factor sign-in required", await ErrorAsync(passwordOnly));

            var me = await GetAsync("/api/v1/platform/me", TestData.MfaToken(userId));
            Assert.Equal(HttpStatusCode.OK, me.StatusCode);
            var body = JsonDocument.Parse(await me.Content.ReadAsStringAsync(Cancel)).RootElement;
            Assert.Equal([PlatformRoles.Owner], body.GetProperty("roles").EnumerateArray().Select(role => role.GetString()));
            Assert.Equal(PlatformPermissions.All.Order(StringComparer.Ordinal), body.GetProperty("permissions").EnumerateArray().Select(p => p.GetString()!));

            // A platform role opens no company's admin area.
            var admin = await GetAsync("/api/v1/admin/dashboard", token);
            Assert.Equal(HttpStatusCode.Forbidden, admin.StatusCode);
            Assert.Equal("Admin access required", await ErrorAsync(admin));
        }
        finally
        {
            await DeleteUserAsync(db, userId);
        }
    }

    [Fact]
    public async Task Without_a_platform_role_the_platform_is_closed()
    {
        // The company's owner: every tenant permission, no platform role.
        var owner = await GetAsync("/api/v1/platform/me", TestData.MfaToken(TestData.OwnerId));
        Assert.Equal(HttpStatusCode.Forbidden, owner.StatusCode);
        Assert.Equal("Platform access required", await ErrorAsync(owner));

        Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync("/api/v1/platform/me", TestData.CustomerToken(TestData.CustomerId))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync("/api/v1/platform/me", token: null)).StatusCode);
    }

    [Fact]
    public async Task A_revoked_or_unknown_role_closes_the_platform_at_once()
    {
        await using var db = await api.OpenDatabaseAsync();
        var (userId, _) = await CreateUserAsync(db);
        try
        {
            await GrantAsync(db, userId, PlatformRoles.Auditor);
            Assert.Equal(HttpStatusCode.OK, (await GetAsync("/api/v1/platform/me", TestData.MfaToken(userId))).StatusCode);

            await db.ExecuteAsync("DELETE FROM platform_staff_assignments WHERE user_id = @userId", new { userId });
            Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync("/api/v1/platform/me", TestData.MfaToken(userId))).StatusCode);

            await GrantAsync(db, userId, "superuser");
            Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync("/api/v1/platform/me", TestData.MfaToken(userId))).StatusCode);
        }
        finally
        {
            await DeleteUserAsync(db, userId);
        }
    }

    [Fact]
    public async Task A_user_with_neither_a_membership_nor_a_platform_role_cannot_sign_in()
    {
        await using var db = await api.OpenDatabaseAsync();
        var (userId, email) = await CreateUserAsync(db);
        try
        {
            var login = await PostAsync("/api/v1/auth/staff/login", JsonSerializer.Serialize(new { email, password = Password }));
            Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);
        }
        finally
        {
            await DeleteUserAsync(db, userId);
        }
    }

    [Fact]
    public async Task The_command_grants_only_the_first_owner_once_and_records_it()
    {
        // Every test class that grants platform_owner is in one collection, which xunit runs one test at a time.
        await using var db = await api.OpenDatabaseAsync();
        var (userId, email) = await CreateUserAsync(db);
        var (secondId, secondEmail) = await CreateUserAsync(db);
        try
        {
            await db.ExecuteAsync("""
                INSERT INTO tenant_memberships (id, tenant_id, user_id, status) VALUES
                  (UUID(), @tenant, @userId, 'active'), (UUID(), @tenant, @secondId, 'active');
                """, new { tenant = TestData.TenantId, userId, secondId });

            Assert.Equal(PlatformOwnerGrant.Granted, await PlatformOwnerBootstrap.GrantAsync(db, email.ToUpperInvariant(), Cancel));
            Assert.Equal(PlatformOwnerGrant.AlreadyOwner, await PlatformOwnerBootstrap.GrantAsync(db, email, Cancel));

            // Another staff member: the command is not a way to add owners.
            Assert.Equal(PlatformOwnerGrant.OwnerExists, await PlatformOwnerBootstrap.GrantAsync(db, secondEmail, Cancel));
            Assert.Equal(0, await db.ExecuteScalarAsync<int>(
                "SELECT (SELECT COUNT(*) FROM platform_staff_assignments WHERE user_id = @secondId) + (SELECT COUNT(*) FROM platform_audit_events WHERE target_id = @secondId)",
                new { secondId }));

            Assert.Equal([PlatformRoles.Owner], await db.QueryAsync<string>("SELECT role_key FROM platform_staff_assignments WHERE user_id = @userId", new { userId }));
            var audit = (await db.QueryAsync<(string Action, string? Actor, string Reason)>(
                "SELECT action, actor_user_id, reason FROM platform_audit_events WHERE target_id = @userId", new { userId })).ToList();
            Assert.Equal([(PlatformOwnerBootstrap.AuditAction, (string?)null, "grant-platform-owner command")], audit);

            Assert.Equal(HttpStatusCode.OK, (await GetAsync("/api/v1/platform/me", TestData.MfaToken(userId))).StatusCode);
        }
        finally
        {
            await DeleteUserAsync(db, userId);
            await DeleteUserAsync(db, secondId);
        }
    }

    [Fact]
    public async Task The_command_grants_nothing_to_an_unknown_email_or_a_user_who_is_not_staff()
    {
        await using var db = await api.OpenDatabaseAsync();
        var (userId, email) = await CreateUserAsync(db);
        try
        {
            Assert.Equal(PlatformOwnerGrant.UserNotFound, await PlatformOwnerBootstrap.GrantAsync(db, $"nobody-{Guid.NewGuid():N}@example.test", Cancel));

            // Like a customer's old users row: no membership in any company.
            Assert.Equal(PlatformOwnerGrant.NotStaff, await PlatformOwnerBootstrap.GrantAsync(db, email, Cancel));
            Assert.Equal(0, await db.ExecuteScalarAsync<int>(
                "SELECT (SELECT COUNT(*) FROM platform_staff_assignments WHERE user_id = @userId) + (SELECT COUNT(*) FROM platform_audit_events WHERE target_id = @userId)",
                new { userId }));
        }
        finally
        {
            await DeleteUserAsync(db, userId);
        }
    }

    private static async Task<(string Id, string Email)> CreateUserAsync(MySqlConnection db)
    {
        var id = Guid.NewGuid().ToString();
        var email = $"platform-{id[..8]}@example.test";
        await db.ExecuteAsync(
            "INSERT INTO users (id, email, password_hash, first_name, last_name) VALUES (@id, @email, @hash, 'Platform', 'Tester')",
            new { id, email, hash = PasswordHash });
        return (id, email);
    }

    private static async Task GrantAsync(MySqlConnection db, string userId, string role) =>
        await db.ExecuteAsync("INSERT INTO platform_staff_assignments (user_id, role_key) VALUES (@userId, @role)", new { userId, role });

    private static async Task DeleteUserAsync(MySqlConnection db, string userId) =>
        await db.ExecuteAsync("""
            DELETE FROM platform_audit_events WHERE target_id = @userId;
            DELETE FROM platform_staff_assignments WHERE user_id = @userId;
            DELETE FROM refresh_token_sessions WHERE user_id = @userId;
            DELETE FROM tenant_memberships WHERE user_id = @userId;
            DELETE FROM users WHERE id = @userId;
            """, new { userId });

    private async Task<HttpResponseMessage> GetAsync(string path, string? token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return await api.CreateClient().SendAsync(request, Cancel);
    }

    private async Task<HttpResponseMessage> PostAsync(string path, string json) =>
        await api.CreateClient().PostAsync(path, new StringContent(json, Encoding.UTF8, "application/json"), Cancel);

    private static async Task<string?> ErrorAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync(Cancel)).RootElement.GetProperty("error").GetString();
}
