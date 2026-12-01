using Dapper;
using MySqlConnector;
using NexoraRent.Core.Tenancy;
using NexoraRent.Infrastructure.Migrations;

namespace NexoraRent.IntegrationTests;

/// <summary>
/// The tenancy backfill (docs/adr/0007-tenant-aware-keys.md, step 2) on the seeded database.
/// The users they change are their own. They run on their own, after the other tests: the
/// backfill touches every table, and the tests add a second tenant for a moment.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class TenancyBackfillRuns
{
    public const string Name = "Tenancy backfill";
}

[Collection(TenancyBackfillRuns.Name)]
public class TenancyBackfillTests(ApiFixture api)
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_seeded_database_has_one_active_tenant_with_a_legal_entity_and_a_brand()
    {
        await using var db = await api.OpenDatabaseAsync();

        var tenant = await db.QuerySingleAsync<(string Id, string Slug, string Status)>("SELECT id, slug, status FROM tenants");
        Assert.Equal("active", tenant.Status);
        Assert.Matches("^[a-z0-9]+(-[a-z0-9]+)*$", tenant.Slug);
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM legal_entities WHERE tenant_id = @Id", new { tenant.Id }));
        Assert.Equal(
            tenant.Slug,
            await db.ExecuteScalarAsync<string>(
                "SELECT b.slug FROM brands b JOIN legal_entities l ON l.tenant_id = b.tenant_id AND l.id = b.legal_entity_id WHERE b.tenant_id = @Id",
                new { tenant.Id }));
    }

    [Fact]
    public async Task Every_existing_row_belongs_to_the_initial_tenant_after_a_run()
    {
        await using var db = await api.OpenDatabaseAsync();

        // A row written by today's code, which does not know tenants yet. Removed again, because
        // other tests count the messages.
        var messageId = Guid.NewGuid().ToString();
        await db.ExecuteAsync(
            "INSERT INTO contact_messages (id, name, email, message) VALUES (@messageId, 'Backfill', 'backfill@example.test', 'no tenant yet')",
            new { messageId });
        try
        {
            var result = await TenancyBackfill.RunAsync(db, Cancel);

            Assert.False(result.TenantCreated);
            Assert.True(result.RowsAssigned >= 1);
            // No "nothing unassigned" check: tests running in parallel keep inserting rows without a tenant.
            Assert.Equal(
                result.TenantId,
                await db.ExecuteScalarAsync<string>("SELECT tenant_id FROM contact_messages WHERE id = @messageId", new { messageId }));
        }
        finally
        {
            await db.ExecuteAsync("DELETE FROM contact_messages WHERE id = @messageId", new { messageId });
        }
    }

    [Fact]
    public async Task Staff_users_get_a_membership_with_their_mapped_role_and_customers_none()
    {
        await using var db = await api.OpenDatabaseAsync();
        await TenancyBackfill.RunAsync(db, Cancel);

        Assert.Equal([TenantRoles.Owner], await RolesAsync(db, TestData.OwnerId));
        Assert.Equal([TenantRoles.LegacyOperationsStaff], await RolesAsync(db, TestData.StaffId));
        Assert.Null(await MembershipStatusAsync(db, TestData.CustomerId));
    }

    [Fact]
    public async Task A_role_change_moves_the_membership_and_bumps_its_permissions_version()
    {
        await using var db = await api.OpenDatabaseAsync();
        var userId = await CreateUserAsync(db, "staff");
        await TenancyBackfill.RunAsync(db, Cancel);
        var version = await VersionAsync(db, userId);
        Assert.Equal([TenantRoles.LegacyOperationsStaff], await RolesAsync(db, userId));

        await db.ExecuteAsync("UPDATE users SET role = 'manager' WHERE id = @userId", new { userId });
        await TenancyBackfill.RunAsync(db, Cancel);
        Assert.Equal([TenantRoles.Administrator], await RolesAsync(db, userId));
        Assert.True(await VersionAsync(db, userId) > version);

        await db.ExecuteAsync("UPDATE users SET role = 'customer' WHERE id = @userId", new { userId });
        await TenancyBackfill.RunAsync(db, Cancel);
        Assert.Equal("removed", await MembershipStatusAsync(db, userId));
        Assert.Empty(await RolesAsync(db, userId));

        await db.ExecuteAsync("UPDATE users SET role = 'driver' WHERE id = @userId", new { userId });
        await TenancyBackfill.RunAsync(db, Cancel);
        Assert.Equal("active", await MembershipStatusAsync(db, userId));
        Assert.Equal([TenantRoles.DeliveryDriver], await RolesAsync(db, userId));
    }

    [Fact]
    public async Task A_tenant_created_before_the_company_name_existed_takes_it_later()
    {
        await using var db = await api.OpenDatabaseAsync();
        var tenantId = await db.ExecuteScalarAsync<string>("SELECT id FROM tenants");
        // As after `migrate` on an empty database: the placeholder name, no domain yet.
        await db.ExecuteAsync("""
            UPDATE tenants SET name = 'NexoraRent', slug = 'nexorarent' WHERE id = @tenantId;
            UPDATE legal_entities SET legal_name = 'NexoraRent' WHERE tenant_id = @tenantId;
            UPDATE brands SET name = 'NexoraRent', slug = 'nexorarent' WHERE tenant_id = @tenantId;
            INSERT INTO settings (`key`, `value`) VALUES ('company_name', '"Drini Rentals"');
            """, new { tenantId });
        try
        {
            await TenancyBackfill.RunAsync(db, Cancel);

            Assert.Equal(("Drini Rentals", "drini-rentals"), await db.QuerySingleAsync<(string, string)>("SELECT name, slug FROM tenants WHERE id = @tenantId", new { tenantId }));
            Assert.Equal(("Drini Rentals", "drini-rentals"), await db.QuerySingleAsync<(string, string)>("SELECT name, slug FROM brands WHERE tenant_id = @tenantId", new { tenantId }));
            Assert.Equal("Drini Rentals", await db.ExecuteScalarAsync<string>("SELECT legal_name FROM legal_entities WHERE tenant_id = @tenantId", new { tenantId }));

            // A name someone chose is never overwritten.
            await db.ExecuteAsync("UPDATE tenants SET name = 'Chosen' WHERE id = @tenantId", new { tenantId });
            await db.ExecuteAsync("UPDATE settings SET `value` = '\"Other\"' WHERE `key` = 'company_name'");
            await TenancyBackfill.RunAsync(db, Cancel);
            Assert.Equal("Chosen", await db.ExecuteScalarAsync<string>("SELECT name FROM tenants WHERE id = @tenantId", new { tenantId }));
        }
        finally
        {
            // Other tests read the settings.
            await db.ExecuteAsync("DELETE FROM settings WHERE `key` = 'company_name'");
        }
    }

    [Fact]
    public async Task A_second_run_without_changes_changes_nothing()
    {
        await using var db = await api.OpenDatabaseAsync();
        await TenancyBackfill.RunAsync(db, Cancel);

        var again = await TenancyBackfill.RunAsync(db, Cancel);

        Assert.False(again.TenantCreated);
        Assert.Equal(0, again.MembershipsSynced);
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM tenants"));
    }

    [Fact]
    public async Task With_two_tenants_nothing_is_assigned_and_unassigned_rows_are_reported()
    {
        await using var db = await api.OpenDatabaseAsync();
        var secondTenant = Guid.NewGuid().ToString();
        var messageId = Guid.NewGuid().ToString();
        await db.ExecuteAsync("INSERT INTO tenants (id, slug, name, status, created_at) VALUES (@secondTenant, @slug, 'Second', 'trial', CURRENT_TIMESTAMP + INTERVAL 1 DAY)",
            new { secondTenant, slug = $"second-{secondTenant[..8]}" });
        try
        {
            await db.ExecuteAsync(
                "INSERT INTO contact_messages (id, name, email, message) VALUES (@messageId, 'Orphan', 'orphan@example.test', 'whose?')",
                new { messageId });

            var result = await TenancyBackfill.RunAsync(db, Cancel);

            Assert.Null(result.TenantId);
            Assert.Equal(0, result.RowsAssigned);
            Assert.Null(await db.ExecuteScalarAsync<string>("SELECT tenant_id FROM contact_messages WHERE id = @messageId", new { messageId }));
            // At least this one: messages the other tests sent since the last run have no tenant either.
            Assert.True((await TenancyBackfill.CountUnassignedAsync(db, Cancel))["contact_messages"] >= 1);
        }
        finally
        {
            await db.ExecuteAsync("DELETE FROM contact_messages WHERE id = @messageId", new { messageId });
            await db.ExecuteAsync("DELETE FROM tenants WHERE id = @secondTenant", new { secondTenant });
        }
    }

    [Fact]
    public async Task A_row_cannot_point_at_a_tenant_that_does_not_exist()
    {
        await using var db = await api.OpenDatabaseAsync();

        var error = await Assert.ThrowsAsync<MySqlException>(() => db.ExecuteAsync(
            "UPDATE contact_messages SET tenant_id = @missing LIMIT 1", new { missing = Guid.NewGuid().ToString() }));

        Assert.Equal(MySqlErrorCode.NoReferencedRow2, error.ErrorCode);
    }

    private static async Task<string> CreateUserAsync(MySqlConnection db, string role)
    {
        var id = Guid.NewGuid().ToString();
        await db.ExecuteAsync(
            "INSERT INTO users (id, email, password_hash, first_name, last_name, role) VALUES (@id, @email, 'x', 'Backfill', 'User', @role)",
            new { id, email = $"backfill-{id[..8]}@example.test", role });
        return id;
    }

    private static async Task<List<string>> RolesAsync(MySqlConnection db, string userId) =>
        (await db.QueryAsync<string>("""
            SELECT a.role_key FROM membership_role_assignments a
            JOIN tenant_memberships m ON m.tenant_id = a.tenant_id AND m.id = a.membership_id
            WHERE m.user_id = @userId ORDER BY a.role_key
            """, new { userId })).ToList();

    private static Task<string?> MembershipStatusAsync(MySqlConnection db, string userId) =>
        db.ExecuteScalarAsync<string?>("SELECT status FROM tenant_memberships WHERE user_id = @userId", new { userId });

    private static Task<int> VersionAsync(MySqlConnection db, string userId) =>
        db.ExecuteScalarAsync<int>("SELECT permissions_version FROM tenant_memberships WHERE user_id = @userId", new { userId });
}
