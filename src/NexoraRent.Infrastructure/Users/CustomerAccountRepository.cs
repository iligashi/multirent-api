using Dapper;
using MySqlConnector;
using NexoraRent.Core.Users;
using NexoraRent.Infrastructure.Data;
using NexoraRent.Infrastructure.Migrations;

namespace NexoraRent.Infrastructure.Users;

/// <summary>
/// <c>customer_accounts</c> (docs/adr/0004-staff-identity-and-customer-accounts.md). Every query
/// is keyed by tenant: an id or email of another tenant's customer finds nothing.
/// </summary>
public sealed class CustomerAccountRepository(MySqlConnectionFactory connections) : ICustomerAccountRepository
{
    private const string SelectById =
        "SELECT id, email, first_name, last_name, phone FROM customer_accounts WHERE tenant_id = @tenantId AND id = @id";

    public async Task<User?> GetByIdAsync(string tenantId, string id, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        return await FindAsync(connection, tenantId, id, cancellationToken);
    }

    public async Task<UserCredentials?> GetCredentialsByEmailAsync(string tenantId, string email, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<CredentialsRow>(new CommandDefinition(
            """
            SELECT id, email, password_hash, first_name, last_name, phone
            FROM customer_accounts WHERE tenant_id = @tenantId AND email = @email
            """,
            new { tenantId, email }, cancellationToken: cancellationToken));

        return row is null
            ? null
            : new UserCredentials(ToUser(tenantId, new ProfileRow { Id = row.Id, Email = row.Email, FirstName = row.FirstName, LastName = row.LastName, Phone = row.Phone }), row.PasswordHash);
    }

    public async Task<User?> CreateAsync(string tenantId, NewUser customer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(customer);
        await using var connection = await connections.OpenAsync(cancellationToken);

        var id = Guid.NewGuid().ToString();
        try
        {
            await connection.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO customer_accounts (id, tenant_id, email, password_hash, first_name, last_name, phone)
                VALUES (@id, @tenantId, @Email, @PasswordHash, @FirstName, @LastName, @Phone)
                """,
                new { id, tenantId, customer.Email, customer.PasswordHash, customer.FirstName, customer.LastName, customer.Phone },
                cancellationToken: cancellationToken));
        }
        catch (MySqlException exception) when (exception.ErrorCode == MySqlErrorCode.DuplicateKeyEntry)
        {
            // uq_customer_accounts_tenant_email decides, also between two sign-ups at once.
            return null;
        }

        return await FindAsync(connection, tenantId, id, cancellationToken);
    }

    public async Task<User?> UpdateProfileAsync(string tenantId, string id, ProfileChanges changes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(changes);
        await using var connection = await connections.OpenAsync(cancellationToken);

        await connection.ExecuteAsync(new CommandDefinition(
            """
            UPDATE customer_accounts
            SET first_name = COALESCE(@FirstName, first_name),
                last_name = COALESCE(@LastName, last_name),
                phone = COALESCE(@Phone, phone)
            WHERE tenant_id = @tenantId AND id = @id
            """,
            new { tenantId, id, changes.FirstName, changes.LastName, changes.Phone },
            cancellationToken: cancellationToken));

        return await FindAsync(connection, tenantId, id, cancellationToken);
    }

    public async Task<LoyaltySummary?> GetLoyaltyAsync(string tenantId, string id, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        return await connection.QuerySingleOrDefaultAsync<LoyaltySummary>(new CommandDefinition(
            "SELECT points_balance, tier FROM loyalty_accounts WHERE tenant_id = @tenantId AND customer_account_id = @id",
            new { tenantId, id }, cancellationToken: cancellationToken));
    }

    public async Task<bool> TakeOverLegacyCustomerAsync(string tenantId, string email, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var parameters = new { tenantId, email };

        // The same id, as the backfill gives every customer it copies.
        var created = await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT IGNORE INTO customer_accounts (id, tenant_id, email, password_hash, first_name, last_name, phone, avatar_url, is_verified, created_at)
            SELECT u.id, @tenantId, u.email, u.password_hash, u.first_name, u.last_name, u.phone, u.avatar_url,
                   COALESCE(u.is_verified, false), COALESCE(u.created_at, CURRENT_TIMESTAMP)
            FROM users u
            WHERE u.email = @email AND u.role = 'customer'
              AND NOT EXISTS (SELECT 1 FROM customer_accounts c WHERE c.id = u.id)
            """, parameters, transaction, cancellationToken: cancellationToken));
        if (created == 0)
        {
            return false;
        }

        // What the previous release wrote for this customer before the account existed.
        foreach (var table in CustomerAccountsBackfill.CustomerTables)
        {
            await connection.ExecuteAsync(new CommandDefinition(
                $"""
                UPDATE `{table}` t
                JOIN users u ON u.id = t.user_id
                SET t.customer_account_id = u.id
                WHERE u.email = @email AND t.tenant_id = @tenantId AND t.customer_account_id IS NULL
                """, parameters, transaction, cancellationToken: cancellationToken));
        }

        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private static async Task<User?> FindAsync(MySqlConnection connection, string tenantId, string id, CancellationToken cancellationToken)
    {
        var row = await connection.QuerySingleOrDefaultAsync<ProfileRow>(
            new CommandDefinition(SelectById, new { tenantId, id }, cancellationToken: cancellationToken));
        return row is null ? null : ToUser(tenantId, row);
    }

    private static User ToUser(string tenantId, ProfileRow row) => new()
    {
        Id = row.Id,
        Email = row.Email,
        FirstName = row.FirstName,
        LastName = row.LastName,
        Phone = row.Phone,
        Role = "customer",
        Subject = SubjectType.Customer,
        TenantId = tenantId,
    };

    private sealed record ProfileRow
    {
        public required string Id { get; init; }
        public required string Email { get; init; }
        public required string FirstName { get; init; }
        public required string LastName { get; init; }
        public string? Phone { get; init; }
    }

    private sealed record CredentialsRow
    {
        public required string Id { get; init; }
        public required string Email { get; init; }
        public required string PasswordHash { get; init; }
        public required string FirstName { get; init; }
        public required string LastName { get; init; }
        public string? Phone { get; init; }
    }
}
