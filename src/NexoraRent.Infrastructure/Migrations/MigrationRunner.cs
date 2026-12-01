using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using Microsoft.Extensions.Logging;
using MySqlConnector;

namespace NexoraRent.Infrastructure.Migrations;

/// <summary>One schema migration: a SQL file run as a whole, in name order.</summary>
public sealed record Migration(string Name, string Sql);

/// <summary>
/// Applies the SQL migrations in <c>Migrations/Sql</c> (embedded in this assembly), as Express's
/// <c>server/src/db/migrate.js</c> did: the same <c>_migrations</c> table and the same advisory lock
/// name, so a database Express already migrated is picked up where it stopped and the two runners
/// never apply a file at the same time.
/// <para>
/// Express's <c>003_local_data.sql</c> is not carried over: it was a snapshot of a local database
/// (users with password hashes, among them an owner, reservations, messages) that would land in
/// every new install. Databases that applied it keep its rows and its <c>_migrations</c> entry;
/// starter data comes from <see cref="DatabaseSeed"/>.
/// </para>
/// <para>
/// MySQL DDL is not transactional, so there are no down migrations: migrations must be additive
/// and stay compatible with the previous release (see the operations notes).
/// </para>
/// </summary>
public sealed partial class MigrationRunner(ILogger<MigrationRunner> logger)
{
    private const string ResourcePrefix = "migrations/";

    /// <summary>
    /// The first migration that needs every tenant-owned row to have a tenant (ADR 7, step 3).
    /// The backfill runs before it and every later file, and they are refused while rows are left.
    /// </summary>
    public const string TenancyEnforceMigration = "008_tenancy_enforce.sql";

    /// <summary>The migration after which customers sign in to <c>customer_accounts</c> (ADR 4, cutover).</summary>
    public const string CustomerCutoverMigration = "010_customer_accounts_cutover.sql";

    /// <summary>The migration that drops <c>users.role</c> and the customer <c>user_id</c> columns (ADR 4, contract).</summary>
    public const string CustomerContractMigration = "011_customer_accounts_contract.sql";

    /// <summary>The embedded migrations, in the order they are applied.</summary>
    public static IReadOnlyList<Migration> All { get; } = Load();

    /// <summary>
    /// <c>nexorarent:migrations:</c> and the first 16 hex digits of the SHA-256 of the database name,
    /// as in Express, so one lock covers both runners of one database.
    /// </summary>
    public static string LockName(string database)
    {
        ArgumentNullException.ThrowIfNull(database);
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(database)));
        return $"nexorarent:migrations:{hash[..16]}";
    }

    /// <summary>
    /// As Express's <c>validateMigrationCredentials</c>: in production the migration account is a
    /// separate, release-only account, never the runtime one.
    /// </summary>
    public static IReadOnlyList<string> CredentialProblems(
        string? user, string? password, string? migrationUser, string? migrationPassword, bool isProduction)
    {
        var problems = new List<string>();
        if (!isProduction)
        {
            return problems;
        }

        if (string.IsNullOrWhiteSpace(user)) problems.Add("DB_USER is required as the runtime username");
        if (string.IsNullOrWhiteSpace(migrationUser)) problems.Add("MIGRATION_DB_USER is required in production");
        if (string.IsNullOrEmpty(migrationPassword)) problems.Add("MIGRATION_DB_PASSWORD is required in production");
        if (!string.IsNullOrEmpty(migrationUser) && migrationUser == user) problems.Add("MIGRATION_DB_USER must be different from DB_USER");
        if (!string.IsNullOrEmpty(migrationPassword) && migrationPassword == password) problems.Add("MIGRATION_DB_PASSWORD must be different from DB_PASSWORD");
        return problems;
    }

    /// <summary>Applies every migration not yet in <c>_migrations</c>; returns the names it applied.</summary>
    public async Task<IReadOnlyList<string>> RunAsync(string connectionString, CancellationToken cancellationToken)
    {
        // CHAR(36) ids are read as strings (the backfill reads tenant ids), whoever built the string.
        // User variables: a migration may build a statement (011 looks up generated key names).
        var settings = new MySqlConnectionStringBuilder(connectionString) { GuidFormat = MySqlGuidFormat.None, AllowUserVariables = true };
        if (string.IsNullOrWhiteSpace(settings.Database))
        {
            throw new InvalidOperationException("The migration connection needs a database name.");
        }

        await using var connection = new MySqlConnection(settings.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        var lockName = LockName(settings.Database);
        var acquired = await connection.ExecuteScalarAsync<long?>(
            new CommandDefinition("SELECT GET_LOCK(@lockName, 60)", new { lockName }, cancellationToken: cancellationToken));
        if (acquired != 1)
        {
            throw new InvalidOperationException($"Could not acquire the migration lock for {settings.Database}");
        }

        try
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                CREATE TABLE IF NOT EXISTS _migrations (
                  id INT AUTO_INCREMENT PRIMARY KEY,
                  name VARCHAR(255) NOT NULL UNIQUE,
                  executed_at TIMESTAMP DEFAULT CURRENT_TIMESTAMP
                )
                """, cancellationToken: cancellationToken));

            var applied = (await connection.QueryAsync<string>(
                new CommandDefinition("SELECT name FROM _migrations", cancellationToken: cancellationToken))).ToHashSet(StringComparer.Ordinal);

            var ran = new List<string>();
            var tenancyChecked = false;
            foreach (var migration in All)
            {
                if (applied.Contains(migration.Name))
                {
                    LogAlreadyApplied(migration.Name);
                    continue;
                }

                // MySQL DDL is not transactional: a file that failed half way cannot simply be
                // run again. So the tenantless rows that would fail the NOT NULL changes are
                // assigned, or reported, before the enforce file starts.
                if (!tenancyChecked && string.CompareOrdinal(migration.Name, TenancyEnforceMigration) >= 0)
                {
                    var left = await BackfillAsync(connection, cancellationToken);
                    if (left.Length > 0)
                    {
                        throw new InvalidOperationException(
                            $"{migration.Name} needs a tenant on every row. Assign these first: {left}");
                    }

                    tenancyChecked = true;
                }

                // Customers sign in to customer_accounts from the cutover on, and the contract drops
                // what they were copied from (ADR 4). The copy, and the staff memberships from
                // users.role, were made by the `migrate` of the releases before the contract, which
                // this one no longer has: a database they did not reach is refused, not half done.
                if (migration.Name is CustomerCutoverMigration or CustomerContractMigration)
                {
                    var left = await NotCarriedOverAsync(connection, cancellationToken);
                    if (left.Count > 0)
                    {
                        throw new InvalidOperationException(
                            $"{migration.Name} needs every customer in customer_accounts and every staff user in a membership. "
                            + "Run `migrate` of the cutover release (ADR 4, step 3.1) first. Not carried over: "
                            + string.Join(", ", left.Select(item => $"{item.Key}={item.Value}")));
                    }
                }

                // One file is one multi-statement command, as mysql2's multipleStatements ran it.
                // No timeout: a migration on a large table may take minutes.
                await connection.ExecuteAsync(new CommandDefinition(migration.Sql, commandTimeout: 0, cancellationToken: cancellationToken));
                await connection.ExecuteAsync(new CommandDefinition(
                    "INSERT INTO _migrations (name) VALUES (@name)", new { name = migration.Name }, cancellationToken: cancellationToken));
                LogApplied(migration.Name);
                ran.Add(migration.Name);
            }

            // Still under the migration lock, so two deploys never backfill at once. After the
            // enforce file no row can lack a tenant; the run still names the initial tenant.
            var unassigned = await BackfillAsync(connection, cancellationToken);
            if (unassigned.Length > 0)
            {
                LogUnassigned(unassigned);
            }

            return ran;
        }
        finally
        {
            // CancellationToken.None: the lock is released even when the run was cancelled.
            await connection.ExecuteAsync("SELECT RELEASE_LOCK(@lockName)", new { lockName });
        }
    }

    /// <summary>Runs the tenancy backfill; returns the tables that still have tenantless rows, as "table=count, ...".</summary>
    private async Task<string> BackfillAsync(MySqlConnection connection, CancellationToken cancellationToken)
    {
        var backfill = await TenancyBackfill.RunAsync(connection, cancellationToken);
        LogBackfill(backfill.TenantId ?? "(several tenants)", backfill.TenantCreated, backfill.RowsAssigned);
        var unassigned = await TenancyBackfill.CountUnassignedAsync(connection, cancellationToken);
        return string.Join(", ", unassigned.Select(table => $"{table.Key}={table.Value}"));
    }

    /// <summary>
    /// What the cutover and the contract need carried over and is not, by kind: <c>customers</c>
    /// (customer users without an account), <c>staff</c> (staff users without a membership), and
    /// per table the rows that still point at a user and not at a customer account. Empty when
    /// there is nothing, and once <c>users.role</c> is gone.
    /// </summary>
    private static async Task<Dictionary<string, long>> NotCarriedOverAsync(MySqlConnection connection, CancellationToken cancellationToken)
    {
        var left = new Dictionary<string, long>(StringComparer.Ordinal);
        var hasRole = await connection.ExecuteScalarAsync<long>(new CommandDefinition("""
            SELECT COUNT(*) FROM information_schema.columns
            WHERE table_schema = DATABASE() AND table_name = 'users' AND column_name = 'role'
            """, cancellationToken: cancellationToken)) > 0;
        if (!hasRole)
        {
            return left;
        }

        // The tables and columns these read exist from 009 on, which runs before both files.
        var checks = new (string Kind, string Sql)[]
        {
            ("customers", "SELECT COUNT(*) FROM users u WHERE u.role = 'customer' AND NOT EXISTS (SELECT 1 FROM customer_accounts c WHERE c.id = u.id)"),
            ("staff", "SELECT COUNT(*) FROM users u WHERE u.role <> 'customer' AND NOT EXISTS (SELECT 1 FROM tenant_memberships m WHERE m.user_id = u.id)"),
            ("reservations", "SELECT COUNT(*) FROM reservations WHERE user_id IS NOT NULL AND customer_account_id IS NULL"),
            ("reviews", "SELECT COUNT(*) FROM reviews WHERE customer_account_id IS NULL"),
            ("loyalty_accounts", "SELECT COUNT(*) FROM loyalty_accounts WHERE customer_account_id IS NULL"),
            ("notification_log", "SELECT COUNT(*) FROM notification_log WHERE user_id IS NOT NULL AND customer_account_id IS NULL"),
        };
        foreach (var (kind, sql) in checks)
        {
            var count = await connection.ExecuteScalarAsync<long>(new CommandDefinition(sql, commandTimeout: 0, cancellationToken: cancellationToken));
            if (count > 0)
            {
                left[kind] = count;
            }
        }

        return left;
    }

    private static List<Migration> Load()
    {
        var assembly = typeof(MigrationRunner).Assembly;
        return assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith(ResourcePrefix, StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .Select(name => new Migration(name[ResourcePrefix.Length..], Read(assembly, name)))
            .ToList();
    }

    private static string Read(Assembly assembly, string resource)
    {
        using var stream = assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"Missing migration resource {resource}"));
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Migration {Name} already applied")]
    private partial void LogAlreadyApplied(string name);

    [LoggerMessage(Level = LogLevel.Information, Message = "Migration {Name} applied")]
    private partial void LogApplied(string name);

    [LoggerMessage(Level = LogLevel.Information, Message = "Tenancy backfill: tenant {TenantId} (created: {Created}), {Rows} rows assigned")]
    private partial void LogBackfill(string tenantId, bool created, int rows);

    [LoggerMessage(Level = LogLevel.Error, Message = "Rows without a tenant in a multi-tenant database: {Tables}")]
    private partial void LogUnassigned(string tables);
}
