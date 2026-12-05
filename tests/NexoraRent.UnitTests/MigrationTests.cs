using NexoraRent.Core.Tenancy;
using NexoraRent.Infrastructure.Migrations;

namespace NexoraRent.UnitTests;

public class MigrationTests
{
    [Fact]
    public void The_express_schema_migrations_are_embedded_in_order_without_the_local_snapshot()
    {
        // 003_local_data.sql (a local database snapshot with user accounts) is left out on purpose.
        Assert.Equal(
            [
                "001_initial_schema.sql", "002_features.sql", "004_admin_audit_log.sql",
                "005_booking_and_session_safety.sql", "006_admin_audit_change_summary.sql",
                "007_tenancy_expand.sql", MigrationRunner.TenancyEnforceMigration, "009_customer_accounts_expand.sql", MigrationRunner.CustomerCutoverMigration,
                MigrationRunner.CustomerContractMigration, "012_support_sessions.sql", "013_staff_mfa.sql", "014_brand_car_prices.sql",
                "015_rental_drivers.sql",
                "016_booking_concurrency.sql",
                "017_settings_unquote.sql",
                "018_branches.sql",
                "019_document_scans.sql",
                "020_car_and_brand_branches.sql",
                "021_branch_scope_keys.sql",
                "022_subscription_billing.sql",
                "023_email_outbox.sql",
                "024_invitation_branch_scopes.sql",
            ],
            MigrationRunner.All.Select(migration => migration.Name));
        Assert.All(MigrationRunner.All, migration => Assert.False(string.IsNullOrWhiteSpace(migration.Sql)));
    }

    [Fact]
    public void Every_new_table_uses_the_schema_collation()
    {
        // MySQL 8 refuses a foreign key between columns of different collations, and a table
        // created without one gets the server default (utf8mb4_0900_ai_ci), not ours. MariaDB
        // accepts it, so only CI would notice.
        var tables = MigrationRunner.All
            .SelectMany(migration => System.Text.RegularExpressions.Regex.Matches(
                    migration.Sql, @"CREATE TABLE[^;]*;", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                .Select(match => (migration.Name, Table: match.Value)))
            .ToList();

        Assert.NotEmpty(tables);
        Assert.All(tables, table => Assert.True(
            table.Table.Contains("COLLATE=utf8mb4_unicode_ci", StringComparison.Ordinal),
            $"{table.Name}: {table.Table[..Math.Min(60, table.Table.Length)]}"));
    }

    [Fact]
    public void The_lock_name_is_the_one_express_takes()
    {
        // createHash('sha256').update('drenas_rentacar').digest('hex').slice(0, 16) in migrate.js.
        Assert.Equal("nexorarent:migrations:2fba055ca30ddefa", MigrationRunner.LockName("drenas_rentacar"));
    }

    [Fact]
    public void Production_needs_a_separate_migration_account()
    {
        Assert.Empty(MigrationRunner.CredentialProblems(null, null, null, null, isProduction: false));
        Assert.Empty(MigrationRunner.CredentialProblems("app", "runtime-secret", "migrator", "release-secret", isProduction: true));

        Assert.Equal(
            ["DB_USER is required as the runtime username", "MIGRATION_DB_USER is required in production", "MIGRATION_DB_PASSWORD is required in production"],
            MigrationRunner.CredentialProblems(null, null, null, null, isProduction: true));
        Assert.Equal(
            ["MIGRATION_DB_USER must be different from DB_USER", "MIGRATION_DB_PASSWORD must be different from DB_PASSWORD"],
            MigrationRunner.CredentialProblems("app", "same", "app", "same", isProduction: true));
    }

    [Fact]
    public void The_owner_password_is_given_or_random_outside_production()
    {
        Assert.Equal(("a-long-password", false), DatabaseSeed.OwnerPassword("a-long-password", isProduction: true));

        var (first, generated) = DatabaseSeed.OwnerPassword(null, isProduction: false);
        Assert.True(generated);
        Assert.Matches("^[A-Za-z0-9_-]{24}$", first);
        Assert.NotEqual(first, DatabaseSeed.OwnerPassword(null, isProduction: false).Password);

        Assert.Equal("SEED_ADMIN_PASSWORD is required in production",
            Assert.Throws<InvalidOperationException>(() => DatabaseSeed.OwnerPassword(null, isProduction: true)).Message);
        Assert.Equal("SEED_ADMIN_PASSWORD must be at least 12 characters",
            Assert.Throws<InvalidOperationException>(() => DatabaseSeed.OwnerPassword("short", isProduction: false)).Message);
    }

    [Theory]
    [InlineData("Nexora Rent a Car", "nexora-rent-a-car")]
    [InlineData("  Drenas -- Rent  ", "drenas-rent")]
    [InlineData("Rent Ë Çka", "rent-e-cka")]
    [InlineData("Straße Šport Łódź", "strasse-sport-lodz")]
    [InlineData("", "main")]
    [InlineData("!!!", "main")]
    [InlineData("App", "main")]
    [InlineData("www", "main")]
    public void Tenant_slugs_are_subdomain_safe_and_never_reserved(string name, string expected)
    {
        Assert.Equal(expected, TenancyBackfill.Slugify(name));
    }

    [Fact]
    public void Slugs_are_cut_to_63_characters_without_a_trailing_hyphen()
    {
        var slug = TenancyBackfill.Slugify(new string('a', 62) + " bcd");

        Assert.Equal(new string('a', 62), slug);
    }

    [Fact]
    public void The_contract_drops_every_user_id_index_by_name_before_its_column()
    {
        // A composite key would otherwise lose user_id and become unique on tenant_id alone.
        var sql = MigrationRunner.All.Single(migration => migration.Name == MigrationRunner.CustomerContractMigration).Sql;

        Assert.True(sql.IndexOf("DROP INDEX uq_loyalty_accounts_tenant_user", StringComparison.Ordinal)
            < sql.IndexOf("ALTER TABLE notification_log DROP COLUMN user_id", StringComparison.Ordinal));
        Assert.Contains("DROP INDEX idx_res_user, DROP COLUMN user_id", sql, StringComparison.Ordinal);
        Assert.Contains("DROP INDEX idx_loyalty_accounts_user", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void The_backfill_covers_every_table_the_expand_migration_gives_a_tenant_id()
    {
        var sql = MigrationRunner.All.Single(migration => migration.Name == "007_tenancy_expand.sql").Sql;
        var altered = System.Text.RegularExpressions.Regex.Matches(sql, @"ALTER TABLE (\w+) ADD COLUMN tenant_id")
            .Select(match => match.Groups[1].Value);

        Assert.Equal(altered.Order(StringComparer.Ordinal), TenancyBackfill.TenantOwnedTables.Order(StringComparer.Ordinal));
    }
}
