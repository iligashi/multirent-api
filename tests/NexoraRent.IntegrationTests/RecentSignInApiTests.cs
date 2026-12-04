using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using NexoraRent.Core.Tenancy;

namespace NexoraRent.IntegrationTests;

/// <summary>Owner changes need a recent sign-in, renewed with the password (ADR 19).</summary>
public class RecentSignInApiTests(ApiFixture api)
{
    private const string Reauthenticate = "/api/v1/auth/staff/reauthenticate";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_owner_change_waits_for_the_password_and_other_changes_do_not()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        await using var db = await api.OpenDatabaseAsync();
        var email = $"member-{Guid.NewGuid():N}@example.test";
        try
        {
            // The world's owner gets the world's password, so they can confirm it.
            await db.ExecuteAsync(
                "UPDATE users SET password_hash = (SELECT password_hash FROM customer_accounts WHERE tenant_id = @Tenant AND id = @Customer) WHERE id = @Owner",
                new { world.Ids.Tenant, world.Ids.Customer, world.Ids.Owner });
            var userId = Guid.NewGuid().ToString();
            var membershipId = Guid.NewGuid().ToString();
            await db.ExecuteAsync("""
                INSERT INTO users (id, email, password_hash, first_name, last_name) VALUES (@userId, @email, 'x', 'Test', 'Member');
                INSERT INTO tenant_memberships (id, tenant_id, user_id, status) VALUES (@membershipId, @Tenant, @userId, 'active');
                INSERT INTO membership_role_assignments (tenant_id, membership_id, role_key) VALUES (@Tenant, @membershipId, @role);
                """, new { userId, membershipId, email, role = TenantRoles.Accountant, world.Ids.Tenant });

            var refreshed = TestData.AccessToken(world.Ids.Owner);
            var roles = $"/api/v1/admin/staff/{membershipId}/roles";

            // Other changes need nothing more.
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, roles, refreshed, new { role_keys = new[] { TenantRoles.FinanceManager } })).Status);

            // A token from a refresh, or a sign-in older than five minutes, cannot grant the owner role or invite an owner.
            foreach (var token in new[] { refreshed, TestData.RecentToken(world.Ids.Owner, TimeSpan.FromMinutes(6)) })
            {
                var refused = await SendAsync(HttpMethod.Put, roles, token, new { role_keys = new[] { TenantRoles.Owner } });
                Assert.Equal(HttpStatusCode.Forbidden, refused.Status);
                Assert.Equal("recent_sign_in_required", refused.Body.GetProperty("code").GetString());
            }

            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Post, "/api/v1/admin/staff/invitations", refreshed,
                new { email = $"owner-{Guid.NewGuid():N}@example.test", role_key = TenantRoles.Owner })).Status);

            // A wrong password changes nothing; the right one gives a token that can.
            var wrong = await SendAsync(HttpMethod.Post, Reauthenticate, refreshed, new { password = "not the password" });
            Assert.Equal(HttpStatusCode.BadRequest, wrong.Status);
            Assert.Equal("wrong_password", wrong.Body.GetProperty("code").GetString());
            Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Post, Reauthenticate, null, new { password = TenantWorld.Password })).Status);

            var confirmed = await SendAsync(HttpMethod.Post, Reauthenticate, refreshed, new { password = TenantWorld.Password });
            Assert.Equal(HttpStatusCode.OK, confirmed.Status);
            var recent = confirmed.Body.GetProperty("accessToken").GetString()!;
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, roles, recent, new { role_keys = new[] { TenantRoles.Owner } })).Status);

            // Customers never re-authenticate as staff.
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Post, Reauthenticate,
                TestData.CustomerToken(world.Ids.Customer, tenantId: world.Ids.Tenant), new { password = TenantWorld.Password })).Status);
        }
        finally
        {
            await db.ExecuteAsync("DELETE FROM users WHERE email = @email", new { email });
        }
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
        var text = await response.Content.ReadAsStringAsync(Cancel);
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }
}
