using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using MySqlConnector;
using NexoraRent.Core.Platform;
using NexoraRent.Core.Tenancy;

namespace NexoraRent.IntegrationTests;

/// <summary>
/// A company managing its own staff (ADR 17), on a company of each test's own. Every account a
/// test creates is deleted again at its end.
/// </summary>
public class StaffApiTests(ApiFixture api)
{
    private const string Password = "a long enough password";
    private const string Accept = "/api/v1/auth/staff/invitations/accept";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_invitee_joins_with_the_invited_role_and_a_removed_member_keeps_nothing()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        await using var db = await api.OpenDatabaseAsync();
        var owner = TestData.AccessToken(world.Ids.Owner);
        var email = $"agent-{Guid.NewGuid():N}@example.test";
        try
        {
            var list = await OkAsync(await SendAsync(HttpMethod.Get, "/api/v1/admin/staff", owner));
            Assert.True(list.GetProperty("manages_owners").GetBoolean());
            var me = Assert.Single(list.GetProperty("members").EnumerateArray());
            Assert.Equal(world.Ids.Membership, me.GetProperty("membership_id").GetString());
            Assert.True(me.GetProperty("is_you").GetBoolean());
            Assert.DoesNotContain(TenantRoles.LegacyOperationsStaff, Strings(list.GetProperty("assignable_roles")));

            // Invited as an agent: the token comes back once, and the database keeps only its hash.
            var invited = await SendAsync(HttpMethod.Post, "/api/v1/admin/staff/invitations", owner, new { email = email.ToUpperInvariant(), role_key = TenantRoles.ReservationAgent });
            Assert.Equal(HttpStatusCode.Created, invited.Status);
            var token = invited.Body.GetProperty("token").GetString()!;
            Assert.Equal(email, invited.Body.GetProperty("invitation").GetProperty("email").GetString());
            Assert.Equal(OwnerInvitationTokens.Hash(token), await db.ExecuteScalarAsync<string>(
                "SELECT token_hash FROM tenant_invitations WHERE tenant_id = @Tenant AND email = @email", new { world.Ids.Tenant, email }));
            Assert.Contains(email, (await OkAsync(await SendAsync(HttpMethod.Get, "/api/v1/admin/staff", owner))).GetProperty("invitations")
                .EnumerateArray().Select(invitation => invitation.GetProperty("email").GetString()));

            Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, Accept, null, new { token, password = Password, first_name = "Agent", last_name = "Smith" })).Status);
            var (userId, membershipId) = await MemberAsync(db, world, email);
            var agent = TestData.AccessToken(userId);
            Assert.Equal(new[] { TenantRoles.ReservationAgent }, await RolesAsync(db, world, membershipId));
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, "/api/v1/admin/reservations", agent)).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Get, "/api/v1/admin/staff", agent)).Status);

            // Roles are replaced as a whole.
            var changed = await OkAsync(await SendAsync(HttpMethod.Put, $"/api/v1/admin/staff/{membershipId}/roles", owner,
                new { role_keys = new[] { TenantRoles.FleetManager, TenantRoles.ReservationAgent, TenantRoles.FleetManager } }));
            Assert.Equal(new[] { TenantRoles.FleetManager, TenantRoles.ReservationAgent }, Strings(changed.GetProperty("member").GetProperty("roles")).Order(StringComparer.Ordinal));

            // Removed: out of the list, no access, and no roles kept.
            var removed = await OkAsync(await SendAsync(HttpMethod.Put, $"/api/v1/admin/staff/{membershipId}/status", owner, new { status = "removed" }));
            Assert.Empty(removed.GetProperty("member").GetProperty("roles").EnumerateArray());
            Assert.DoesNotContain(membershipId, (await OkAsync(await SendAsync(HttpMethod.Get, "/api/v1/admin/staff", owner))).GetProperty("members")
                .EnumerateArray().Select(member => member.GetProperty("membership_id").GetString()));
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Get, "/api/v1/admin/reservations", agent)).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Put, $"/api/v1/admin/staff/{membershipId}/status", owner, new { status = "active" })).Status);

            // Invited back as a content editor: only that role, even if an old role row was left over.
            await db.ExecuteAsync(
                "INSERT INTO membership_role_assignments (tenant_id, membership_id, role_key) VALUES (@Tenant, @membershipId, @admin)",
                new { world.Ids.Tenant, membershipId, admin = TenantRoles.Administrator });
            var again = await SendAsync(HttpMethod.Post, "/api/v1/admin/staff/invitations", owner, new { email, role_key = TenantRoles.ContentEditor });
            Assert.Equal(HttpStatusCode.Created, again.Status);
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, Accept, null, new { token = again.Body.GetProperty("token").GetString(), password = Password })).Status);
            Assert.Equal((userId, membershipId), await MemberAsync(db, world, email));
            Assert.Equal(new[] { TenantRoles.ContentEditor }, await RolesAsync(db, world, membershipId));
        }
        finally
        {
            await DeleteUsersAsync(db, email);
        }
    }

    [Fact]
    public async Task Owners_are_managed_only_by_owners_and_nobody_changes_themselves()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        await using var db = await api.OpenDatabaseAsync();
        var owner = TestData.AccessToken(world.Ids.Owner);
        var adminEmail = $"admin-{Guid.NewGuid():N}@example.test";
        var platformEmail = $"platform-{Guid.NewGuid():N}@example.test";
        try
        {
            var (adminUser, adminMembership) = await AddMemberAsync(db, world, adminEmail, TenantRoles.Administrator);
            var admin = TestData.AccessToken(adminUser);
            Assert.False((await OkAsync(await SendAsync(HttpMethod.Get, "/api/v1/admin/staff", admin))).GetProperty("manages_owners").GetBoolean());

            await AssertErrorAsync(
                SendAsync(HttpMethod.Post, "/api/v1/admin/staff/invitations", admin, new { email = "new-owner@example.test", role_key = TenantRoles.Owner }),
                HttpStatusCode.Forbidden, "Only an owner can invite or change an owner");
            await AssertErrorAsync(
                SendAsync(HttpMethod.Put, $"/api/v1/admin/staff/{world.Ids.Membership}/status", admin, new { status = "suspended" }),
                HttpStatusCode.Forbidden, "Only an owner can invite or change an owner");
            await AssertErrorAsync(
                SendAsync(HttpMethod.Put, $"/api/v1/admin/staff/{world.Ids.Membership}/roles", admin, new { role_keys = new[] { TenantRoles.Administrator } }),
                HttpStatusCode.Forbidden, "Only an owner can invite or change an owner");

            // An administrator may not make anyone, themselves included, an owner; and nobody changes themselves.
            await AssertErrorAsync(
                SendAsync(HttpMethod.Put, $"/api/v1/admin/staff/{adminMembership}/roles", admin, new { role_keys = new[] { TenantRoles.Owner } }),
                HttpStatusCode.Conflict, "You cannot change your own roles or access");
            await AssertErrorAsync(
                SendAsync(HttpMethod.Put, $"/api/v1/admin/staff/{world.Ids.Membership}/status", owner, new { status = "removed" }),
                HttpStatusCode.Conflict, "You cannot change your own roles or access");

            // MySQL matches ids whatever their case, so an id in capitals is still yourself.
            await AssertErrorAsync(
                SendAsync(HttpMethod.Put, $"/api/v1/admin/staff/{world.Ids.Membership.ToUpperInvariant()}/status", owner, new { status = "suspended" }),
                HttpStatusCode.Conflict, "You cannot change your own roles or access");
            await AssertErrorAsync(
                SendAsync(HttpMethod.Put, $"/api/v1/admin/staff/{world.Ids.Membership.ToUpperInvariant()}/roles", owner, new { role_keys = new[] { TenantRoles.Accountant } }),
                HttpStatusCode.Conflict, "You cannot change your own roles or access");
            Assert.Equal(new[] { TenantRoles.Owner }, await RolesAsync(db, world, world.Ids.Membership));

            // Someone already on the staff, platform staff and roles that cannot be given are refused.
            await AssertErrorAsync(
                SendAsync(HttpMethod.Post, "/api/v1/admin/staff/invitations", admin, new { email = adminEmail, role_key = TenantRoles.Accountant }),
                HttpStatusCode.Conflict, "This person is already on the staff; change their roles instead");
            await db.ExecuteAsync("""
                INSERT INTO users (id, email, password_hash, first_name, last_name) VALUES (@id, @platformEmail, 'x', 'Platform', 'Support');
                INSERT INTO platform_staff_assignments (user_id, role_key) VALUES (@id, @support);
                """, new { id = Guid.NewGuid().ToString(), platformEmail, support = PlatformRoles.Support });
            await AssertErrorAsync(
                SendAsync(HttpMethod.Post, "/api/v1/admin/staff/invitations", owner, new { email = platformEmail, role_key = TenantRoles.Accountant }),
                HttpStatusCode.Conflict, "Platform staff cannot join a company; they reach it through support sessions");
            Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Post, "/api/v1/admin/staff/invitations", owner,
                new { email = "x@example.test", role_key = TenantRoles.LegacyOperationsStaff })).Status);
            Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Put, $"/api/v1/admin/staff/{adminMembership}/roles", owner,
                new { role_keys = Array.Empty<string>() })).Status);
            await AssertErrorAsync(
                SendAsync(HttpMethod.Put, $"/api/v1/admin/staff/{adminMembership}/roles", owner, new { role_keys = new[] { TenantRoles.LegacyOperationsStaff } }),
                HttpStatusCode.BadRequest, "role_keys must be standard roles that can be given");
            Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Put, $"/api/v1/admin/staff/{adminMembership}/status", owner,
                new { status = "invited" })).Status);

            // Suspending takes access away at once and keeps the roles; reactivating gives it back.
            await OkAsync(await SendAsync(HttpMethod.Put, $"/api/v1/admin/staff/{adminMembership}/status", owner, new { status = "suspended" }));
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Get, "/api/v1/admin/staff", admin)).Status);
            await OkAsync(await SendAsync(HttpMethod.Put, $"/api/v1/admin/staff/{adminMembership}/status", owner, new { status = "active" }));
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, "/api/v1/admin/staff", admin)).Status);

            // An owner may make the administrator an owner too, who then manages owners.
            await OkAsync(await SendAsync(HttpMethod.Put, $"/api/v1/admin/staff/{adminMembership}/roles", owner,
                new { role_keys = new[] { TenantRoles.Owner, TenantRoles.Administrator } }));
            Assert.True((await OkAsync(await SendAsync(HttpMethod.Get, "/api/v1/admin/staff", admin))).GetProperty("manages_owners").GetBoolean());

            // Suspended, reactivated and given new roles: three changes after the first version.
            Assert.Equal(4, await db.ExecuteScalarAsync<int>(
                "SELECT permissions_version FROM tenant_memberships WHERE tenant_id = @Tenant AND id = @adminMembership", new { world.Ids.Tenant, adminMembership }));
        }
        finally
        {
            await DeleteUsersAsync(db, adminEmail, platformEmail);
        }
    }

    [Fact]
    public async Task Invitations_are_replaced_and_revoked_and_owner_invitations_only_by_owners()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        await using var db = await api.OpenDatabaseAsync();
        var owner = TestData.AccessToken(world.Ids.Owner);
        var adminEmail = $"admin-{Guid.NewGuid():N}@example.test";
        var email = $"invitee-{Guid.NewGuid():N}@example.test";
        var ownerEmail = $"owner-{Guid.NewGuid():N}@example.test";
        try
        {
            var (adminUser, _) = await AddMemberAsync(db, world, adminEmail, TenantRoles.Administrator);
            var admin = TestData.AccessToken(adminUser);

            // A second invitation to one email replaces the first.
            var first = await SendAsync(HttpMethod.Post, "/api/v1/admin/staff/invitations", admin, new { email, role_key = TenantRoles.ReservationAgent });
            var second = await SendAsync(HttpMethod.Post, "/api/v1/admin/staff/invitations", admin, new { email, role_key = TenantRoles.FleetManager });
            Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Post, Accept, null,
                new { token = first.Body.GetProperty("token").GetString(), password = Password, first_name = "In", last_name = "Vitee" })).Status);

            // Revoked: the link no longer works, and a second revoke finds nothing.
            var secondId = second.Body.GetProperty("invitation").GetProperty("id").GetString();
            Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, $"/api/v1/admin/staff/invitations/{secondId}", admin)).Status);
            Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Post, Accept, null,
                new { token = second.Body.GetProperty("token").GetString(), password = Password, first_name = "In", last_name = "Vitee" })).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Delete, $"/api/v1/admin/staff/invitations/{secondId}", admin)).Status);
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM users WHERE email = @email", new { email }));

            // An owner's invitation can be revoked or replaced by owners only.
            var ownerInvite = await SendAsync(HttpMethod.Post, "/api/v1/admin/staff/invitations", owner, new { email = ownerEmail, role_key = TenantRoles.Owner });
            Assert.Equal(HttpStatusCode.Created, ownerInvite.Status);
            var ownerInviteId = ownerInvite.Body.GetProperty("invitation").GetProperty("id").GetString();
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Delete, $"/api/v1/admin/staff/invitations/{ownerInviteId}", admin)).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Post, "/api/v1/admin/staff/invitations", admin,
                new { email = ownerEmail, role_key = TenantRoles.Accountant })).Status);
            Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, $"/api/v1/admin/staff/invitations/{ownerInviteId}", owner)).Status);
        }
        finally
        {
            await DeleteUsersAsync(db, adminEmail, email, ownerEmail);
        }
    }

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

    private static async Task<(string UserId, string MembershipId)> MemberAsync(MySqlConnection db, TenantWorld world, string email) =>
        await db.QuerySingleAsync<(string, string)>("""
            SELECT u.id, m.id FROM users u JOIN tenant_memberships m ON m.user_id = u.id
            WHERE u.email = @email AND m.tenant_id = @Tenant AND m.status = 'active'
            """, new { email, world.Ids.Tenant });

    private static async Task<IReadOnlyList<string>> RolesAsync(MySqlConnection db, TenantWorld world, string membershipId) =>
        (await db.QueryAsync<string>(
            "SELECT role_key FROM membership_role_assignments WHERE tenant_id = @Tenant AND membership_id = @membershipId ORDER BY role_key",
            new { world.Ids.Tenant, membershipId })).ToList();

    private static async Task DeleteUsersAsync(MySqlConnection db, params string[] emails) =>
        await db.ExecuteAsync("DELETE FROM users WHERE email IN @emails", new { emails });

    private static IEnumerable<string> Strings(JsonElement list) => list.EnumerateArray().Select(item => item.GetString()!);

    private static Task<JsonElement> OkAsync((HttpStatusCode Status, JsonElement Body) response)
    {
        Assert.True(response.Status == HttpStatusCode.OK, $"{response.Status}: {response.Body}");
        return Task.FromResult(response.Body);
    }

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
        var text = await response.Content.ReadAsStringAsync(Cancel);
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }
}
