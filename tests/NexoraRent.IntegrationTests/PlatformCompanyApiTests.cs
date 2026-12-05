using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using MySqlConnector;
using NexoraRent.Core.Platform;
using NexoraRent.Core.Tenancy;

namespace NexoraRent.IntegrationTests;

/// <summary>
/// Company management of docs/adr/0009-platform-administration-and-support-access.md: create a
/// company with its brand, domain and owner invitation, accept the invitation, and move the company
/// through its lifecycle, each step audited. Shares a collection with <see cref="PlatformAccessApiTests"/>,
/// whose command test needs to be the only one granting <c>platform_owner</c> while it runs.
/// </summary>
[Collection(PlatformOwnerTests.Name)]
public class PlatformCompanyApiTests(ApiFixture api)
{
    private const string Password = "correct horse battery staple";
    private const string PasswordHash = "$2a$12$PSPRUFzAiMBKknv4s/E7oO6mniEytDIPCmM/hxiNHQt0sdvCdANLC";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_company_is_created_its_owner_joins_and_its_status_opens_and_closes_it()
    {
        await using var db = await api.OpenDatabaseAsync();
        var platformUser = await CreateUserAsync(db);
        var slug = $"co-{Guid.NewGuid():N}"[..20];
        var ownerEmail = $"owner-{slug}@example.test";
        string? tenantId = null;
        try
        {
            await GrantAsync(db, platformUser, PlatformRoles.Owner);
            var platform = TestData.MfaToken(platformUser);

            var created = await SendAsync(HttpMethod.Post, "/api/v1/platform/companies", platform,
                new { name = "Matrix Rentals", slug, owner_email = ownerEmail.ToUpperInvariant(), currency = "chf", country = "ch" });
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var body = await JsonAsync(created);
            tenantId = body.GetProperty("company").GetProperty("id").GetString()!;
            Assert.Equal($"{slug}.nexorarent.com", body.GetProperty("company").GetProperty("host").GetString());
            var invitation = body.GetProperty("owner_invitation");
            Assert.Equal(ownerEmail, invitation.GetProperty("email").GetString());
            var token = invitation.GetProperty("token").GetString()!;

            // The database keeps only the token's hash.
            Assert.Equal(OwnerInvitationTokens.Hash(token), await db.ExecuteScalarAsync<string>(
                "SELECT token_hash FROM tenant_invitations WHERE tenant_id = @tenantId", new { tenantId }));
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM tenant_invitations WHERE token_hash = @token", new { token }));
            Assert.Equal(("trial", "CHF", "CH"), await db.QuerySingleAsync<(string, string, string)>("""
                SELECT t.status, l.currency, l.country FROM tenants t JOIN legal_entities l ON l.tenant_id = t.id WHERE t.id = @tenantId
                """, new { tenantId }));

            // A new company starts its 14-day trial of MultiRent (ADR 21).
            var trial = await db.QuerySingleAsync<(string Status, DateTime EndsAt)>(
                "SELECT status, trial_ends_at FROM tenant_subscriptions WHERE tenant_id = @tenantId", new { tenantId });
            Assert.Equal("trialing", trial.Status);
            Assert.InRange(trial.EndsAt, DateTime.UtcNow.AddDays(14).AddMinutes(-5), DateTime.UtcNow.AddDays(14).AddMinutes(5));

            var listed = (await JsonAsync(await SendAsync(HttpMethod.Get, "/api/v1/platform/companies", platform)))
                .GetProperty("companies").EnumerateArray().Single(company => company.GetProperty("id").GetString() == tenantId);
            Assert.Equal([$"{slug}.nexorarent.com"], listed.GetProperty("domains").EnumerateArray().Select(d => d.GetString()));
            Assert.Equal(slug, listed.GetProperty("brands")[0].GetProperty("slug").GetString());
            Assert.Empty(listed.GetProperty("owners").EnumerateArray());
            Assert.Equal(ownerEmail, listed.GetProperty("pending_owner_invitation").GetProperty("email").GetString());

            // The store opens on its platform subdomain while the company is in trial.
            Assert.Equal(HttpStatusCode.OK, (await StoreAsync(slug)).StatusCode);

            // A new account needs names and a long enough password; a refused try does not use the token.
            var incomplete = await SendAsync(HttpMethod.Post, "/api/v1/auth/staff/invitations/accept", null, new { token, password = Password });
            Assert.Equal(HttpStatusCode.BadRequest, incomplete.StatusCode);
            var accepted = await SendAsync(HttpMethod.Post, "/api/v1/auth/staff/invitations/accept", null,
                new { token, password = Password, first_name = "Matrix", last_name = "Owner" });
            Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
            Assert.Equal(tenantId, (await JsonAsync(accepted)).GetProperty("tenant").GetProperty("id").GetString());
            Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Post, "/api/v1/auth/staff/invitations/accept", null,
                new { token, password = Password, first_name = "Matrix", last_name = "Owner" })).StatusCode);

            var ownerToken = await StaffLoginAsync(ownerEmail);
            Assert.Equal(HttpStatusCode.OK, (await AdminAsync(ownerToken, tenantId)).StatusCode);

            // Suspending needs a reason, closes the admin area and the store; reopening restores both.
            Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Post, $"/api/v1/platform/companies/{tenantId}/suspend", platform, new { })).StatusCode);
            await AssertStatusAsync(await SendAsync(HttpMethod.Post, $"/api/v1/platform/companies/{tenantId}/suspend", platform, new { reason = "Unpaid invoice" }), "suspended");
            Assert.Equal(HttpStatusCode.Forbidden, (await AdminAsync(ownerToken, tenantId)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await StoreAsync(slug)).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(HttpMethod.Post, $"/api/v1/platform/companies/{tenantId}/suspend", platform, new { reason = "Twice" })).StatusCode);

            await AssertStatusAsync(await SendAsync(HttpMethod.Post, $"/api/v1/platform/companies/{tenantId}/reopen", platform, new { reason = "Paid" }), "active");
            Assert.Equal(HttpStatusCode.OK, (await AdminAsync(ownerToken, tenantId)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await StoreAsync(slug)).StatusCode);

            // Closing needs the slug typed again, and is final.
            var mistyped = await SendAsync(HttpMethod.Post, $"/api/v1/platform/companies/{tenantId}/close", platform, new { reason = "Left", confirm_slug = slug + "x" });
            Assert.Equal(HttpStatusCode.BadRequest, mistyped.StatusCode);
            await AssertStatusAsync(await SendAsync(HttpMethod.Post, $"/api/v1/platform/companies/{tenantId}/close", platform, new { reason = "Left", confirm_slug = slug }), "closed");
            Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(HttpMethod.Post, $"/api/v1/platform/companies/{tenantId}/reopen", platform, new { reason = "Back" })).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(HttpMethod.Post, $"/api/v1/platform/companies/{tenantId}/owner-invitation", platform, new { email = ownerEmail })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await AdminAsync(ownerToken, tenantId)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await StoreAsync(slug)).StatusCode);

            // Every change has its audit row, with who, why and the request; refused tries have none.
            var audit = (await db.QueryAsync<(string Action, string? Actor, string? Reason, string? RequestId)>(
                "SELECT action, actor_user_id, reason, request_id FROM platform_audit_events WHERE target_tenant_id = @tenantId ORDER BY id",
                new { tenantId })).ToList();
            Assert.Equal(["tenant.create", "tenant_invitation.accept", "tenant.suspend", "tenant.reopen", "tenant.close"], audit.Select(row => row.Action));
            Assert.All(audit, row => Assert.NotNull(row.RequestId));
            Assert.All(audit.Where(row => row.Action.StartsWith("tenant.", StringComparison.Ordinal)), row => Assert.Equal(platformUser, row.Actor));
            Assert.Equal(accepted.Headers.GetValues("X-Request-Id").Single(), audit.Single(row => row.Action == "tenant_invitation.accept").RequestId);
            Assert.Equal(new string?[] { null, null, "Unpaid invoice", "Paid", "Left" }, audit.Select(row => row.Reason));
        }
        finally
        {
            await DeleteCompanyAsync(db, tenantId, ownerEmail);
            await DeleteUserAsync(db, platformUser);
        }
    }

    [Fact]
    public async Task An_existing_account_joins_only_with_its_password_and_a_new_invitation_revokes_the_old()
    {
        await using var db = await api.OpenDatabaseAsync();
        var platformUser = await CreateUserAsync(db);
        var existing = await CreateUserAsync(db);
        var existingEmail = await db.ExecuteScalarAsync<string>("SELECT email FROM users WHERE id = @existing", new { existing });
        var slug = $"co-{Guid.NewGuid():N}"[..20];
        string? tenantId = null;
        try
        {
            await GrantAsync(db, platformUser, PlatformRoles.Owner);
            var platform = TestData.MfaToken(platformUser);

            var created = await JsonAsync(await SendAsync(HttpMethod.Post, "/api/v1/platform/companies", platform,
                new { name = "Second Rentals", slug, owner_email = existingEmail }));
            tenantId = created.GetProperty("company").GetProperty("id").GetString()!;
            var first = created.GetProperty("owner_invitation").GetProperty("token").GetString()!;

            var again = await SendAsync(HttpMethod.Post, $"/api/v1/platform/companies/{tenantId}/owner-invitation", platform, new { email = existingEmail });
            Assert.Equal(HttpStatusCode.Created, again.StatusCode);
            var second = (await JsonAsync(again)).GetProperty("owner_invitation").GetProperty("token").GetString()!;

            Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Post, "/api/v1/auth/staff/invitations/accept", null, new { token = first, password = Password })).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Post, "/api/v1/auth/staff/invitations/accept", null,
                new { token = second, password = "not the password", first_name = "Over", last_name = "Written" })).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, "/api/v1/auth/staff/invitations/accept", null, new { token = second, password = Password })).StatusCode);

            // The account keeps its own password and names, and becomes the company's owner.
            Assert.Equal((PasswordHash, "Platform"), await db.QuerySingleAsync<(string, string)>(
                "SELECT password_hash, first_name FROM users WHERE id = @existing", new { existing }));
            Assert.Equal([TenantRoles.Owner], await db.QueryAsync<string>("""
                SELECT a.role_key FROM tenant_memberships m
                JOIN membership_role_assignments a ON a.tenant_id = m.tenant_id AND a.membership_id = m.id
                WHERE m.tenant_id = @tenantId AND m.user_id = @existing AND m.status = 'active'
                """, new { tenantId, existing }));
            Assert.Equal(HttpStatusCode.OK, (await AdminAsync(TestData.MfaToken(existing), tenantId)).StatusCode);

            Assert.Equal(1, await db.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM platform_audit_events WHERE target_tenant_id = @tenantId AND action = 'tenant.invite_owner'", new { tenantId }));
        }
        finally
        {
            await DeleteCompanyAsync(db, tenantId, ownerEmail: null);
            await DeleteUserAsync(db, existing);
            await DeleteUserAsync(db, platformUser);
        }
    }

    [Fact]
    public async Task Slugs_must_be_free_valid_and_not_reserved()
    {
        await using var db = await api.OpenDatabaseAsync();
        var platformUser = await CreateUserAsync(db);
        try
        {
            await GrantAsync(db, platformUser, PlatformRoles.Owner);
            var platform = TestData.MfaToken(platformUser);
            var taken = await db.ExecuteScalarAsync<string>("SELECT slug FROM tenants WHERE id = @id", new { id = TestData.TenantId });
            string[] refused = ["admin", "api", "Big-Rentals", "-lead", "trail-", "two--hyphens", "xn--punycode", "ümlaut", "", new string('a', 64)];

            Assert.Equal(HttpStatusCode.Conflict, (await CreateAsync(platform, taken!)).StatusCode);
            foreach (var slug in refused)
            {
                Assert.Equal(HttpStatusCode.BadRequest, (await CreateAsync(platform, slug)).StatusCode);
            }

            // Not a count of all tenants: other tests create and remove companies of their own meanwhile.
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM tenants WHERE slug = @taken", new { taken }));
            Assert.Equal(0, await db.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM tenants WHERE slug IN @slugs",
                new { slugs = refused.Concat(refused.Select(s => s.ToLowerInvariant())).Distinct().ToArray() }));
        }
        finally
        {
            await DeleteUserAsync(db, platformUser);
        }
    }

    [Fact]
    public async Task Each_company_route_needs_its_own_permission()
    {
        await using var db = await api.OpenDatabaseAsync();
        var sales = await CreateUserAsync(db);
        var support = await CreateUserAsync(db);
        var auditor = await CreateUserAsync(db);
        var nobody = Guid.NewGuid();
        try
        {
            await GrantAsync(db, sales, PlatformRoles.Sales);
            await GrantAsync(db, support, PlatformRoles.Support);
            await GrantAsync(db, auditor, PlatformRoles.Auditor);

            // 403 before the company is even looked up; 404 shows the permission was enough.
            foreach (var user in new[] { sales, support, auditor })
            {
                Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, "/api/v1/platform/companies", TestData.MfaToken(user))).StatusCode);
                foreach (var action in new[] { "activate", "suspend", "reopen", "close" })
                {
                    Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Post, $"/api/v1/platform/companies/{nobody}/{action}",
                        TestData.MfaToken(user), new { reason = "Testing", confirm_slug = "x" })).StatusCode);
                }
            }

            Assert.Equal(HttpStatusCode.Forbidden, (await CreateAsync(TestData.MfaToken(support), "admin")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await CreateAsync(TestData.MfaToken(auditor), "admin")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await CreateAsync(TestData.MfaToken(sales), "admin")).StatusCode);

            var invite = $"/api/v1/platform/companies/{nobody}/owner-invitation";
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Post, invite, TestData.MfaToken(sales), new { email = "a@example.test" })).StatusCode);
            // Support may not invite owners: an owner invitation is a way into the company without a support session.
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Post, invite, TestData.MfaToken(support), new { email = "a@example.test" })).StatusCode);
        }
        finally
        {
            await DeleteUserAsync(db, sales);
            await DeleteUserAsync(db, support);
            await DeleteUserAsync(db, auditor);
        }
    }

    [Fact]
    public async Task Platform_staff_are_never_made_a_companys_owner()
    {
        await using var db = await api.OpenDatabaseAsync();
        var platformUser = await CreateUserAsync(db);
        var support = await CreateUserAsync(db);
        var later = await CreateUserAsync(db);
        var slug = $"co-{Guid.NewGuid():N}"[..20];
        string? tenantId = null;
        try
        {
            await GrantAsync(db, platformUser, PlatformRoles.Owner);
            await GrantAsync(db, support, PlatformRoles.Support);
            var platform = TestData.MfaToken(platformUser);
            var emailOf = async (string id) => await db.ExecuteScalarAsync<string>("SELECT email FROM users WHERE id = @id", new { id });

            // Not as the owner of a new company, and not as a new owner of an existing one: not even oneself.
            Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(HttpMethod.Post, "/api/v1/platform/companies", platform,
                new { name = "Staff Owned", slug, owner_email = await emailOf(support) })).StatusCode);
            var created = await JsonAsync(await SendAsync(HttpMethod.Post, "/api/v1/platform/companies", platform,
                new { name = "Staff Owned", slug, owner_email = await emailOf(later) }));
            tenantId = created.GetProperty("company").GetProperty("id").GetString()!;
            var token = created.GetProperty("owner_invitation").GetProperty("token").GetString()!;
            foreach (var staff in new[] { support, platformUser })
            {
                Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(HttpMethod.Post, $"/api/v1/platform/companies/{tenantId}/owner-invitation",
                    platform, new { email = await emailOf(staff) })).StatusCode);
            }

            // Someone given a platform role after the invitation was sent cannot accept it either.
            await GrantAsync(db, later, PlatformRoles.Support);
            Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(HttpMethod.Post, "/api/v1/auth/staff/invitations/accept", null,
                new { token, password = Password })).StatusCode);
            Assert.Equal(0, await db.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM tenant_memberships WHERE tenant_id = @tenantId", new { tenantId }));
        }
        finally
        {
            await DeleteCompanyAsync(db, tenantId, ownerEmail: null);
            await DeleteUserAsync(db, later);
            await DeleteUserAsync(db, support);
            await DeleteUserAsync(db, platformUser);
        }
    }

    [Fact]
    public async Task Every_platform_route_refuses_tenant_staff_customers_and_anonymous_callers()
    {
        var routes = api.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.RoutePattern.RawText?.StartsWith("/api/v1/platform", StringComparison.Ordinal) == true)
            .SelectMany(endpoint => (endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? []).Select(method =>
                (Method: new HttpMethod(method), Path: endpoint.RoutePattern.RawText!.Replace("{id}", Guid.NewGuid().ToString(), StringComparison.Ordinal))))
            .ToList();
        Assert.True(routes.Count >= 8);

        foreach (var (method, path) in routes)
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(method, path, TestData.MfaToken(TestData.OwnerId), new { reason = "x" })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(method, path, TestData.CustomerToken(TestData.CustomerId), new { reason = "x" })).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(method, path, null, new { reason = "x" })).StatusCode);
        }
    }

    private Task<HttpResponseMessage> CreateAsync(string token, string slug) =>
        SendAsync(HttpMethod.Post, "/api/v1/platform/companies", token, new { name = "Refused", slug, owner_email = "refused@example.test" });

    private async Task<string> StaffLoginAsync(string email)
    {
        var login = await SendAsync(HttpMethod.Post, "/api/v1/auth/staff/login", null, new { email, password = Password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        return (await JsonAsync(login)).GetProperty("accessToken").GetString()!;
    }

    private async Task<HttpResponseMessage> AdminAsync(string token, string tenantId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/admin/dashboard");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("X-Tenant-Id", tenantId);
        return await api.CreateClient().SendAsync(request, Cancel);
    }

    private async Task<HttpResponseMessage> StoreAsync(string slug)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/cars");
        request.Headers.Add("X-Nexora-Host", TenantSlugs.PlatformHost(slug));
        request.Headers.Add("X-Nexora-Edge-Key", ApiFixture.StorefrontEdgeKey);
        return await api.CreateClient().SendAsync(request, Cancel);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? token, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        if (body is not null && method != HttpMethod.Get)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        }

        return await api.CreateClient().SendAsync(request, Cancel);
    }

    private static async Task AssertStatusAsync(HttpResponseMessage response, string status)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(status, (await JsonAsync(response)).GetProperty("company").GetProperty("status").GetString());
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync(Cancel)).RootElement;

    private static async Task<string> CreateUserAsync(MySqlConnection db)
    {
        var id = Guid.NewGuid().ToString();
        await db.ExecuteAsync(
            "INSERT INTO users (id, email, password_hash, first_name, last_name) VALUES (@id, @email, @hash, 'Platform', 'Tester')",
            new { id, email = $"company-{id[..8]}@example.test", hash = PasswordHash });
        return id;
    }

    private static async Task GrantAsync(MySqlConnection db, string userId, string role) =>
        await db.ExecuteAsync("INSERT INTO platform_staff_assignments (user_id, role_key) VALUES (@userId, @role)", new { userId, role });

    private static async Task DeleteUserAsync(MySqlConnection db, string userId) =>
        await db.ExecuteAsync("""
            DELETE FROM platform_audit_events WHERE target_id = @userId OR actor_user_id = @userId;
            DELETE FROM platform_staff_assignments WHERE user_id = @userId;
            DELETE FROM refresh_token_sessions WHERE user_id = @userId;
            DELETE FROM tenant_memberships WHERE user_id = @userId;
            DELETE FROM users WHERE id = @userId;
            """, new { userId });

    private static async Task DeleteCompanyAsync(MySqlConnection db, string? tenantId, string? ownerEmail)
    {
        if (ownerEmail is not null && await db.ExecuteScalarAsync<string?>("SELECT id FROM users WHERE email = @ownerEmail", new { ownerEmail }) is { } ownerId)
        {
            await DeleteUserAsync(db, ownerId);
        }

        if (tenantId is null)
        {
            return;
        }

        await db.ExecuteAsync("""
            DELETE FROM platform_audit_events WHERE target_tenant_id = @tenantId;
            DELETE FROM admin_audit_log WHERE tenant_id = @tenantId;
            DELETE FROM tenant_invitations WHERE tenant_id = @tenantId;
            DELETE FROM membership_role_assignments WHERE tenant_id = @tenantId;
            DELETE FROM tenant_memberships WHERE tenant_id = @tenantId;
            DELETE FROM tenant_domains WHERE tenant_id = @tenantId;
            DELETE FROM brands WHERE tenant_id = @tenantId;
            DELETE FROM legal_entities WHERE tenant_id = @tenantId;
            DELETE FROM billing_invoices WHERE tenant_id = @tenantId;
            DELETE FROM tenant_subscriptions WHERE tenant_id = @tenantId;
            DELETE FROM tenants WHERE id = @tenantId;
            """, new { tenantId });
    }
}

/// <summary>Test classes that grant <c>platform_owner</c>: xunit runs a collection's tests one at a time.</summary>
public static class PlatformOwnerTests
{
    public const string Name = "Platform owner";
}
