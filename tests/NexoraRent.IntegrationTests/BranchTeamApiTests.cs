using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using MySqlConnector;
using NexoraRent.Core.Tenancy;

namespace NexoraRent.IntegrationTests;

/// <summary>
/// A branch manager running their own team (ADR 23), on a company of each test's own: the
/// members limited to their branches, invited into those branches, with roles they may give.
/// </summary>
public class BranchTeamApiTests(ApiFixture api)
{
    private const string Password = "a long enough password";
    private const string Accept = "/api/v1/auth/staff/invitations/accept";
    private const string Team = "/api/v1/admin/team";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_branch_manager_sees_and_changes_only_their_own_branches_team()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        await using var db = await api.OpenDatabaseAsync();
        var tag = Guid.NewGuid().ToString("N");
        var emails = new[] { $"manager-{tag}@example.test", $"mine-{tag}@example.test", $"theirs-{tag}@example.test", $"admin-{tag}@example.test" };
        try
        {
            var other = await AddBranchAsync(db, world);
            var (managerUser, managerMembership) = await AddMemberAsync(db, world, emails[0], TenantRoles.BranchManager, world.Ids.Location);
            var (_, mineMembership) = await AddMemberAsync(db, world, emails[1], TenantRoles.ReservationAgent, world.Ids.Location);
            var (_, theirsMembership) = await AddMemberAsync(db, world, emails[2], TenantRoles.ReservationAgent, other);
            var (_, adminMembership) = await AddMemberAsync(db, world, emails[3], TenantRoles.Administrator);
            var manager = TestData.AccessToken(managerUser);

            var list = await OkAsync(await SendAsync(HttpMethod.Get, Team, manager));
            Assert.Equal(new[] { mineMembership }, list.GetProperty("members").EnumerateArray().Select(member => member.GetProperty("membership_id").GetString()));
            Assert.Equal(new[] { world.Ids.Location }, Strings(list.GetProperty("branch_ids")));
            var assignable = Strings(list.GetProperty("assignable_roles")).ToList();
            Assert.Contains(TenantRoles.ReservationAgent, assignable);
            Assert.DoesNotContain(TenantRoles.BranchManager, assignable);
            Assert.DoesNotContain(TenantRoles.Administrator, assignable);
            Assert.False(list.GetProperty("manages_owners").GetBoolean());

            // The whole company's staff stays out of reach.
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Get, "/api/v1/admin/staff", manager)).Status);

            // Their own team member: roles they may give, branches of theirs, suspension.
            var changed = await OkAsync(await SendAsync(HttpMethod.Put, $"{Team}/{mineMembership}/roles", manager, new { role_keys = new[] { TenantRoles.FleetManager } }));
            Assert.Equal(new[] { TenantRoles.FleetManager }, Strings(changed.GetProperty("member").GetProperty("roles")));
            Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Put, $"{Team}/{mineMembership}/roles", manager, new { role_keys = new[] { TenantRoles.BranchManager } })).Status);
            Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Put, $"{Team}/{mineMembership}/branches", manager, new { branch_ids = new[] { other } })).Status);
            Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Put, $"{Team}/{mineMembership}/branches", manager, new { branch_ids = Array.Empty<string>() })).Status);
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, $"{Team}/{mineMembership}/status", manager, new { status = "suspended" })).Status);

            // Anyone else is not found, and nothing about them changes; the manager is not their own team.
            foreach (var membershipId in new[] { theirsMembership, adminMembership, world.Ids.Membership })
            {
                Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Put, $"{Team}/{membershipId}/status", manager, new { status = "suspended" })).Status);
                Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Put, $"{Team}/{membershipId}/roles", manager, new { role_keys = new[] { TenantRoles.Auditor } })).Status);
            }

            Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(HttpMethod.Put, $"{Team}/{managerMembership}/roles", manager, new { role_keys = new[] { TenantRoles.Auditor } })).Status);
            Assert.Equal("active", await db.ExecuteScalarAsync<string>(
                "SELECT status FROM tenant_memberships WHERE tenant_id = @Tenant AND id = @adminMembership", new { world.Ids.Tenant, adminMembership }));

            // Staff without the permission have no team.
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Get, Team, TestData.AccessToken((await MemberAsync(db, world, emails[2])).UserId))).Status);
        }
        finally
        {
            await DeleteUsersAsync(db, emails);
        }
    }

    [Fact]
    public async Task A_branch_manager_invites_into_their_branches_and_the_invitee_starts_there()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        await using var db = await api.OpenDatabaseAsync();
        var owner = TestData.RecentToken(world.Ids.Owner);
        var tag = Guid.NewGuid().ToString("N");
        var managerEmail = $"manager-{tag}@example.test";
        var email = $"invitee-{tag}@example.test";
        var ownersPick = $"owners-pick-{tag}@example.test";
        try
        {
            var other = await AddBranchAsync(db, world);
            var (managerUser, _) = await AddMemberAsync(db, world, managerEmail, TenantRoles.BranchManager, world.Ids.Location);
            var manager = TestData.AccessToken(managerUser);

            Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Post, $"{Team}/invitations", manager,
                new { email, role_key = TenantRoles.ReservationAgent })).Status);
            Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Post, $"{Team}/invitations", manager,
                new { email, role_key = TenantRoles.ReservationAgent, branch_ids = new[] { other } })).Status);
            Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Post, $"{Team}/invitations", manager,
                new { email, role_key = TenantRoles.Administrator, branch_ids = new[] { world.Ids.Location } })).Status);

            // An invitation the owner sent to the whole company is not the manager's to replace.
            Assert.Equal(HttpStatusCode.Created, (await SendAsync(HttpMethod.Post, "/api/v1/admin/staff/invitations", owner,
                new { email = ownersPick, role_key = TenantRoles.ReservationAgent })).Status);
            Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(HttpMethod.Post, $"{Team}/invitations", manager,
                new { email = ownersPick, role_key = TenantRoles.ReservationAgent, branch_ids = new[] { world.Ids.Location } })).Status);
            Assert.DoesNotContain(ownersPick, (await OkAsync(await SendAsync(HttpMethod.Get, Team, manager))).GetProperty("invitations")
                .EnumerateArray().Select(invitation => invitation.GetProperty("email").GetString()));

            var invited = await SendAsync(HttpMethod.Post, $"{Team}/invitations", manager,
                new { email, role_key = TenantRoles.ReservationAgent, branch_ids = new[] { world.Ids.Location.ToUpperInvariant() } });
            Assert.Equal(HttpStatusCode.Created, invited.Status);
            Assert.Equal(new[] { world.Ids.Location }, Strings(invited.Body.GetProperty("invitation").GetProperty("branch_ids")));
            // Theirs, beside the test company's own invitation to the same branch.
            Assert.Contains(email, (await OkAsync(await SendAsync(HttpMethod.Get, Team, manager))).GetProperty("invitations")
                .EnumerateArray().Select(invitation => invitation.GetProperty("email").GetString()));

            // The owner's list shows it with its branches too.
            var all = (await OkAsync(await SendAsync(HttpMethod.Get, "/api/v1/admin/staff", owner))).GetProperty("invitations").EnumerateArray()
                .Single(invitation => invitation.GetProperty("email").GetString() == email);
            Assert.Equal(new[] { world.Ids.Location }, Strings(all.GetProperty("branch_ids")));

            Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, Accept, null,
                new { token = invited.Body.GetProperty("token").GetString(), password = Password, first_name = "New", last_name = "Agent" })).Status);
            var (_, membershipId) = await MemberAsync(db, world, email);
            Assert.Equal(new[] { world.Ids.Location }, await db.QueryAsync<string>(
                "SELECT branch_id FROM membership_branch_scopes WHERE tenant_id = @Tenant AND membership_id = @membershipId", new { world.Ids.Tenant, membershipId }));
            Assert.Contains(membershipId, (await OkAsync(await SendAsync(HttpMethod.Get, Team, manager))).GetProperty("members")
                .EnumerateArray().Select(member => member.GetProperty("membership_id").GetString()));

            // A limited invitation never narrows someone already on the staff.
            var again = await SendAsync(HttpMethod.Post, "/api/v1/admin/staff/invitations", owner,
                new { email = managerEmail, role_key = TenantRoles.Auditor, branch_ids = new[] { other } });
            Assert.Equal(HttpStatusCode.Conflict, again.Status);
        }
        finally
        {
            await DeleteUsersAsync(db, managerEmail, email, ownersPick);
        }
    }

    [Fact]
    public async Task A_limited_invitation_into_an_active_membership_is_refused_on_accept()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        await using var db = await api.OpenDatabaseAsync();
        var email = $"member-{Guid.NewGuid():N}@example.test";
        try
        {
            var (_, membershipId) = await AddMemberAsync(db, world, email, TenantRoles.Administrator);
            await db.ExecuteAsync("UPDATE users SET password_hash = @hash WHERE email = @email", new { hash = new NexoraRent.Infrastructure.Users.BCryptPasswordHasher().Hash(Password), email });

            // Written directly: the invite endpoint already refuses a current member, but they may join after the invitation.
            var token = Guid.NewGuid().ToString("N");
            var invitationId = Guid.NewGuid().ToString();
            await db.ExecuteAsync("""
                INSERT INTO tenant_invitations (id, tenant_id, email, role_key, token_hash, invited_by, expires_at)
                  VALUES (@invitationId, @Tenant, @email, 'reservation_agent', @hash, @Owner, UTC_TIMESTAMP() + INTERVAL 1 DAY);
                INSERT INTO invitation_branch_scopes (tenant_id, invitation_id, branch_id) VALUES (@Tenant, @invitationId, @Location);
                """, new { invitationId, world.Ids.Tenant, email, hash = NexoraRent.Core.Platform.OwnerInvitationTokens.Hash(token), world.Ids.Owner, world.Ids.Location });

            Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(HttpMethod.Post, Accept, null, new { token, password = Password })).Status);
            Assert.Equal(0, await db.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM membership_branch_scopes WHERE tenant_id = @Tenant AND membership_id = @membershipId", new { world.Ids.Tenant, membershipId }));
        }
        finally
        {
            await DeleteUsersAsync(db, email);
        }
    }

    private static async Task<(string UserId, string MembershipId)> AddMemberAsync(
        MySqlConnection db, TenantWorld world, string email, string role, string? branchId = null)
    {
        var userId = Guid.NewGuid().ToString();
        var membershipId = Guid.NewGuid().ToString();
        await db.ExecuteAsync("""
            INSERT INTO users (id, email, password_hash, first_name, last_name) VALUES (@userId, @email, 'x', 'Test', 'Member');
            INSERT INTO tenant_memberships (id, tenant_id, user_id, status) VALUES (@membershipId, @Tenant, @userId, 'active');
            INSERT INTO membership_role_assignments (tenant_id, membership_id, role_key) VALUES (@Tenant, @membershipId, @role);
            """, new { userId, membershipId, email, role, world.Ids.Tenant });
        if (branchId is not null)
        {
            await db.ExecuteAsync(
                "INSERT INTO membership_branch_scopes (tenant_id, membership_id, branch_id) VALUES (@Tenant, @membershipId, @branchId)",
                new { world.Ids.Tenant, membershipId, branchId });
        }

        return (userId, membershipId);
    }

    private static async Task<string> AddBranchAsync(MySqlConnection db, TenantWorld world)
    {
        var id = Guid.NewGuid().ToString();
        await db.ExecuteAsync(
            "INSERT INTO branches (id, tenant_id, name, city, is_active) VALUES (@id, @Tenant, @Marker, 'Prishtina', true)",
            new { id, world.Ids.Tenant, world.Ids.Marker });
        return id;
    }

    private static async Task<(string UserId, string MembershipId)> MemberAsync(MySqlConnection db, TenantWorld world, string email) =>
        await db.QuerySingleAsync<(string, string)>("""
            SELECT u.id, m.id FROM users u JOIN tenant_memberships m ON m.user_id = u.id
            WHERE u.email = @email AND m.tenant_id = @Tenant
            """, new { email, world.Ids.Tenant });

    private static async Task DeleteUsersAsync(MySqlConnection db, params string[] emails) =>
        await db.ExecuteAsync("DELETE FROM users WHERE email IN @emails", new { emails });

    private static IEnumerable<string> Strings(JsonElement list) => list.EnumerateArray().Select(item => item.GetString()!);

    private static Task<JsonElement> OkAsync((HttpStatusCode Status, JsonElement Body) response)
    {
        Assert.True(response.Status == HttpStatusCode.OK, $"{response.Status}: {response.Body}");
        return Task.FromResult(response.Body);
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
