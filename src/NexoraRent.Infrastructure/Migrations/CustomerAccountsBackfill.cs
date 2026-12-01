using Dapper;
using MySqlConnector;

namespace NexoraRent.Infrastructure.Migrations;

/// <summary>
/// Customer accounts, step 2 (backfill) of docs/adr/0004-staff-identity-and-customer-accounts.md,
/// for the initial tenant while <c>users.role</c> still tells customers from staff. Run by
/// <see cref="TenancyBackfill"/>; safe to run any number of times, and every deploy runs it again
/// until the cutover, because the code still registers customers in <c>users</c>.
/// <list type="number">
/// <item>Each <c>role = customer</c> user has a customer account with the <b>same id</b> and the
/// same email, password hash and profile; later changes in <c>users</c> are copied over.</item>
/// <item>A staff user with customer history (reservations, reviews, a loyalty account,
/// notification log rows) gets a customer account of its own with a new id, staff identities never
/// book. It starts with the staff user's password hash and is not synced afterwards.</item>
/// <item>Every <c>user_id</c> in those tables gets the <c>customer_account_id</c> of the account
/// with the user's email in the row's tenant. Emails are unique in <c>users</c>, so the match is
/// one account.</item>
/// </list>
/// </summary>
public static class CustomerAccountsBackfill
{
    /// <summary>The tables whose <c>user_id</c> is a customer, linked to <c>customer_account_id</c>.</summary>
    public static IReadOnlyList<string> CustomerTables { get; } = ["reservations", "reviews", "loyalty_accounts", "notification_log"];

    /// <summary>Rows created or changed: accounts added or synced, references linked.</summary>
    public static async Task<int> RunAsync(MySqlConnection connection, string tenantId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (!await HasCustomerColumnAsync(connection, cancellationToken))
        {
            // Before 009_customer_accounts_expand.sql: migrate runs the tenancy backfill before 008 too.
            return 0;
        }

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var parameters = new { tenantId };

        var changed = await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO customer_accounts (id, tenant_id, email, password_hash, first_name, last_name, phone, avatar_url, is_verified, created_at)
            SELECT u.id, @tenantId, u.email, u.password_hash, u.first_name, u.last_name, u.phone, u.avatar_url,
                   COALESCE(u.is_verified, false), COALESCE(u.created_at, CURRENT_TIMESTAMP)
            FROM users u
            WHERE u.role = 'customer'
              AND NOT EXISTS (SELECT 1 FROM customer_accounts c WHERE c.id = u.id)
              AND NOT EXISTS (SELECT 1 FROM customer_accounts c WHERE c.tenant_id = @tenantId AND c.email = u.email)
            """, parameters, transaction, cancellationToken: cancellationToken));

        // Only real differences, so a run without changes reports none.
        changed += await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE customer_accounts c JOIN users u ON u.id = c.id
            SET c.email = u.email, c.password_hash = u.password_hash, c.first_name = u.first_name,
                c.last_name = u.last_name, c.phone = u.phone, c.avatar_url = u.avatar_url,
                c.is_verified = COALESCE(u.is_verified, false)
            WHERE c.tenant_id = @tenantId AND u.role = 'customer'
              AND NOT (c.email <=> u.email AND c.password_hash <=> u.password_hash AND c.first_name <=> u.first_name
                       AND c.last_name <=> u.last_name AND c.phone <=> u.phone AND c.avatar_url <=> u.avatar_url
                       AND c.is_verified <=> COALESCE(u.is_verified, false))
            """, parameters, transaction, cancellationToken: cancellationToken));

        changed += await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO customer_accounts (id, tenant_id, email, password_hash, first_name, last_name, phone, avatar_url, is_verified)
            SELECT UUID(), @tenantId, u.email, u.password_hash, u.first_name, u.last_name, u.phone, u.avatar_url, COALESCE(u.is_verified, false)
            FROM users u
            WHERE u.role <> 'customer'
              AND NOT EXISTS (SELECT 1 FROM customer_accounts c WHERE c.tenant_id = @tenantId AND c.email = u.email)
              AND (EXISTS (SELECT 1 FROM reservations r WHERE r.tenant_id = @tenantId AND r.user_id = u.id)
                   OR EXISTS (SELECT 1 FROM reviews r WHERE r.tenant_id = @tenantId AND r.user_id = u.id)
                   OR EXISTS (SELECT 1 FROM loyalty_accounts l WHERE l.tenant_id = @tenantId AND l.user_id = u.id)
                   OR EXISTS (SELECT 1 FROM notification_log n WHERE n.tenant_id = @tenantId AND n.user_id = u.id))
            """, parameters, transaction, cancellationToken: cancellationToken));

        foreach (var table in CustomerTables)
        {
            changed += await connection.ExecuteAsync(new CommandDefinition($"""
                UPDATE `{table}` t
                JOIN users u ON u.id = t.user_id
                JOIN customer_accounts c ON c.tenant_id = t.tenant_id AND c.email = u.email
                SET t.customer_account_id = c.id
                WHERE t.tenant_id = @tenantId AND NOT (t.customer_account_id <=> c.id)
                """, parameters, transaction, commandTimeout: 0, cancellationToken: cancellationToken));
        }

        await transaction.CommitAsync(cancellationToken);
        return changed;
    }

    /// <summary>
    /// What the backfill has not covered yet, per table (none listed when there is nothing):
    /// <c>users</c> counts customers without a customer account (a sign-up with no booking yet),
    /// the others rows with a <c>user_id</c> but no <c>customer_account_id</c>. The cutover needs
    /// this to be empty, and must still take over sign-ups the previous release makes in
    /// <c>users</c> while it is being deployed.
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, long>> CountUnlinkedAsync(MySqlConnection connection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        if (!await HasCustomerColumnAsync(connection, cancellationToken))
        {
            return counts;
        }

        var customers = await connection.ExecuteScalarAsync<long>(new CommandDefinition("""
            SELECT COUNT(*) FROM users u
            WHERE u.role = 'customer' AND NOT EXISTS (SELECT 1 FROM customer_accounts c WHERE c.id = u.id)
            """, cancellationToken: cancellationToken));
        if (customers > 0)
        {
            counts["users"] = customers;
        }

        foreach (var table in CustomerTables)
        {
            var count = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
                $"SELECT COUNT(*) FROM `{table}` WHERE user_id IS NOT NULL AND customer_account_id IS NULL", cancellationToken: cancellationToken));
            if (count > 0)
            {
                counts[table] = count;
            }
        }

        return counts;
    }

    private static async Task<bool> HasCustomerColumnAsync(MySqlConnection connection, CancellationToken cancellationToken) =>
        await connection.ExecuteScalarAsync<long>(new CommandDefinition("""
            SELECT COUNT(*) FROM information_schema.columns
            WHERE table_schema = DATABASE() AND table_name = 'reservations' AND column_name = 'customer_account_id'
            """, cancellationToken: cancellationToken)) > 0;
}
