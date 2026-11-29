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
            ],
            MigrationRunner.All.Select(migration => migration.Name));
        Assert.All(MigrationRunner.All, migration => Assert.False(string.IsNullOrWhiteSpace(migration.Sql)));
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
}
