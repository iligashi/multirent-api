using System.Text;
using System.Text.Json;
using Dapper;
using MySqlConnector;
using NexoraRent.Core.Platform;

namespace NexoraRent.Infrastructure.Migrations;

/// <summary>What one <see cref="TenancyBackfill.RunAsync"/> did.</summary>
/// <param name="TenantId">The initial tenant, or null when the database has several tenants.</param>
/// <param name="TenantCreated">True when this run created the initial tenant.</param>
/// <param name="RowsAssigned">Rows whose NULL <c>tenant_id</c> was set to the initial tenant.</param>
public sealed record BackfillResult(string? TenantId, bool TenantCreated, int RowsAssigned);

/// <summary>
/// Step 2 of the tenancy rollout (docs/adr/0007-tenant-aware-keys.md, "backfill"). Run by
/// <c>migrate</c> after the SQL files and by <c>seed</c>; safe to run any number of times.
/// <list type="number">
/// <item>Creates the initial tenant, with one legal entity and one brand, when there is none.</item>
/// <item>While the database has exactly one tenant, gives every tenant-owned row with a NULL
/// <c>tenant_id</c> to it. <c>migrate</c> does this right before step 3
/// (<see cref="MigrationRunner.TenancyEnforceMigration"/>) makes the column NOT NULL; after it,
/// nothing is left to assign.</item>
/// <item>Gives a tenant created with the placeholder name the company name, once it is set.</item>
/// </list>
/// With more than one tenant nothing is assigned: a NULL <c>tenant_id</c> then is a bug, and
/// <see cref="CountUnassignedAsync"/> reports it instead of guessing an owner.
/// </summary>
public static class TenancyBackfill
{
    /// <summary>Every existing tenant-owned table (docs/saas/data-ownership.md).</summary>
    public static IReadOnlyList<string> TenantOwnedTables { get; } =
    [
        "locations", "cars", "car_images", "extras", "reservations", "reservation_extras",
        "seasonal_pricing", "pricing_rules", "reviews", "blog_posts", "contact_messages", "settings",
        "car_expenses", "maintenance_types", "maintenance_records", "loyalty_accounts",
        "loyalty_transactions", "loyalty_rewards", "notification_templates", "notification_log",
        "delivery_assignments", "driver_locations", "admin_audit_log",
    ];

    private static readonly Dictionary<char, string> Transliterations = BuildTransliterations();

    private static Dictionary<char, string> BuildTransliterations()
    {
        var table = new Dictionary<char, string> { ['ß'] = "ss", ['æ'] = "ae", ['œ'] = "oe", ['ø'] = "o", ['đ'] = "d", ['ł'] = "l" };
        foreach (var (ascii, letters) in new[]
        {
            ("a", "àáâãäåāăą"),
            ("c", "çćč"),
            ("d", "ď"),
            ("e", "èéêëēėęě"),
            ("g", "ğ"),
            ("i", "ìíîïīı"),
            ("n", "ñńň"),
            ("o", "òóôõöōő"),
            ("r", "ř"),
            ("s", "śšş"),
            ("t", "ťţ"),
            ("u", "ùúûüūůű"),
            ("y", "ýÿ"),
            ("z", "źżž"),
        })
        {
            foreach (var letter in letters)
            {
                table[letter] = ascii;
            }
        }

        return table;
    }

    private const string DefaultName = "NexoraRent";
    private const string FallbackSlug = "main";
    private const int MaxSlugLength = 63;
    private const int BatchSize = 1000;
    private const int MaxAttempts = 5;

    public static async Task<BackfillResult> RunAsync(MySqlConnection connection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);

        // Short transactions and small batches only: `migrate` runs while the previous release
        // still serves requests, and one long transaction over every table deadlocks with them.
        var tenants = (await connection.QueryAsync<string>(new CommandDefinition(
            "SELECT id FROM tenants ORDER BY created_at, id LIMIT 2", cancellationToken: cancellationToken))).ToList();
        if (tenants.Count > 1)
        {
            return new BackfillResult(null, false, 0);
        }

        var settings = await CompanySettingsAsync(connection, cancellationToken);
        var created = tenants.Count == 0;
        var tenantId = created
            ? await RetryOnDeadlockAsync(() => CreateInitialTenantAsync(connection, settings, cancellationToken), cancellationToken)
            : tenants[0];
        if (!created)
        {
            await RetryOnDeadlockAsync(() => NameDefaultTenantAsync(connection, tenantId, settings, cancellationToken), cancellationToken);
        }

        var assigned = 0;
        foreach (var table in await CurrentNamesAsync(connection, cancellationToken))
        {
            int batch;
            do
            {
                batch = await RetryOnDeadlockAsync(() => connection.ExecuteAsync(new CommandDefinition(
                    $"UPDATE `{table}` SET tenant_id = @tenantId WHERE tenant_id IS NULL LIMIT {BatchSize}",
                    new { tenantId }, commandTimeout: 0, cancellationToken: cancellationToken)), cancellationToken);
                assigned += batch;
            }
            while (batch == BatchSize);
        }

        return new BackfillResult(tenantId, created, assigned);
    }

    /// <summary>Tables renamed after 007 gave them a tenant: old name, new name.</summary>
    private static readonly Dictionary<string, string> Renamed = new(StringComparer.Ordinal)
    {
        ["locations"] = "branches", // 018, ADR 14
    };

    /// <summary>
    /// <see cref="TenantOwnedTables"/> under the names they have in this database: before a rename
    /// runs (a new database passes the backfill before 008), the old one; after it, the new one,
    /// never the view that may stand in for the old name.
    /// </summary>
    private static async Task<IReadOnlyList<string>> CurrentNamesAsync(MySqlConnection connection, CancellationToken cancellationToken)
    {
        var tables = (await connection.QueryAsync<string>(new CommandDefinition(
            "SELECT table_name FROM information_schema.tables WHERE table_schema = DATABASE() AND table_type = 'BASE TABLE'",
            cancellationToken: cancellationToken))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. TenantOwnedTables.Select(table =>
            Renamed.TryGetValue(table, out var renamed) && !tables.Contains(table) ? renamed : table)];
    }

    /// <summary>Rows of each tenant-owned table that still have no tenant; empty when there are none.</summary>
    public static async Task<IReadOnlyDictionary<string, long>> CountUnassignedAsync(MySqlConnection connection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var table in await CurrentNamesAsync(connection, cancellationToken))
        {
            var count = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
                $"SELECT COUNT(*) FROM `{table}` WHERE tenant_id IS NULL", cancellationToken: cancellationToken));
            if (count > 0)
            {
                counts[table] = count;
            }
        }

        return counts;
    }

    /// <summary>
    /// A subdomain-safe slug: lowercase ASCII letters, digits and single hyphens, at most 63
    /// characters, not reserved. Latin letters with accents lose them ("Ë" becomes "e", "ß" "ss").
    /// A table, not Unicode normalization: the API runs with invariant globalization, where
    /// normalization leaves non-ASCII text unchanged.
    /// </summary>
    public static string Slugify(string? name)
    {
        var builder = new StringBuilder();
        foreach (var character in name ?? string.Empty)
        {
            var lower = char.ToLowerInvariant(character);
            if (lower is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                builder.Append(lower);
            }
            else if (Transliterations.TryGetValue(lower, out var ascii))
            {
                builder.Append(ascii);
            }
            else if (builder.Length > 0 && builder[^1] != '-')
            {
                builder.Append('-');
            }
        }

        var slug = builder.ToString().Trim('-');
        if (slug.Length > MaxSlugLength)
        {
            slug = slug[..MaxSlugLength].TrimEnd('-');
        }

        return slug.Length == 0 || TenantSlugs.Reserved.Contains(slug) ? FallbackSlug : slug;
    }

    private static async Task<Dictionary<string, string?>> CompanySettingsAsync(MySqlConnection connection, CancellationToken cancellationToken) =>
        (await connection.QueryAsync<(string Key, string Value)>(new CommandDefinition(
            "SELECT `key`, `value` FROM settings WHERE `key` IN ('company_name', 'company_address', 'currency')",
            cancellationToken: cancellationToken)))
        .ToDictionary(row => row.Key, row => JsonString(row.Value), StringComparer.Ordinal);

    private static async Task<string> CreateInitialTenantAsync(MySqlConnection connection, Dictionary<string, string?> settings, CancellationToken cancellationToken)
    {
        var name = settings.GetValueOrDefault("company_name") ?? DefaultName;
        var currency = settings.GetValueOrDefault("currency") is { Length: 3 } code ? code.ToUpperInvariant() : "EUR";
        var slug = Slugify(name);
        var tenantId = Guid.NewGuid().ToString();
        var legalEntityId = Guid.NewGuid().ToString();

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO tenants (id, slug, name, status) VALUES (@tenantId, @slug, @name, 'active');
            INSERT INTO legal_entities (id, tenant_id, legal_name, address, currency)
              VALUES (@legalEntityId, @tenantId, @name, @address, @currency);
            INSERT INTO brands (id, tenant_id, legal_entity_id, slug, name)
              VALUES (@brandId, @tenantId, @legalEntityId, @slug, @name);
            """,
            new
            {
                tenantId, slug, name, legalEntityId, currency,
                address = settings.GetValueOrDefault("company_address"),
                brandId = Guid.NewGuid().ToString(),
            },
            transaction, cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);

        return tenantId;
    }

    /// <summary>
    /// A fresh install runs <c>migrate</c> before <c>seed</c>, so the tenant is created before the
    /// company name exists and gets <see cref="DefaultName"/>. Once the name is set, the tenant, its
    /// legal entity and its brand take it, and the slugs follow while no domain uses them yet.
    /// Names anyone changed are left alone.
    /// </summary>
    private static async Task<int> NameDefaultTenantAsync(MySqlConnection connection, string tenantId, Dictionary<string, string?> settings, CancellationToken cancellationToken)
    {
        if (settings.GetValueOrDefault("company_name") is not { Length: > 0 } name || name == DefaultName)
        {
            return 0;
        }

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var renamed = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE tenants SET name = @name,
              slug = IF(slug = @defaultSlug AND NOT EXISTS (SELECT 1 FROM tenant_domains WHERE tenant_id = @tenantId), @slug, slug)
            WHERE id = @tenantId AND name = @defaultName;
            UPDATE legal_entities SET legal_name = @name WHERE tenant_id = @tenantId AND legal_name = @defaultName;
            UPDATE brands SET name = @name,
              slug = IF(slug = @defaultSlug AND NOT EXISTS (SELECT 1 FROM tenant_domains WHERE tenant_id = @tenantId), @slug, slug)
            WHERE tenant_id = @tenantId AND name = @defaultName;
            """,
            new { tenantId, name, slug = Slugify(name), defaultName = DefaultName, defaultSlug = Slugify(DefaultName) },
            transaction, cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
        return renamed;
    }

    /// <summary>Runs <paramref name="step"/> again when InnoDB chose it as a deadlock victim; every step is idempotent.</summary>
    private static async Task<T> RetryOnDeadlockAsync<T>(Func<Task<T>> step, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await step();
            }
            catch (MySqlException exception) when (exception.ErrorCode is MySqlErrorCode.LockDeadlock or MySqlErrorCode.LockWaitTimeout && attempt < MaxAttempts)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt), cancellationToken);
            }
        }
    }

    private static string? JsonString(string value)
    {
        try
        {
            return JsonElement.Parse(value) is { ValueKind: JsonValueKind.String } element ? element.GetString() : null;
        }
        catch (JsonException)
        {
            return value;
        }
    }
}
