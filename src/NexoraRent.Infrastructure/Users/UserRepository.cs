using Dapper;
using MySqlConnector;
using NexoraRent.Core.Tenancy;
using NexoraRent.Core.Users;
using NexoraRent.Infrastructure.Data;

namespace NexoraRent.Infrastructure.Users;

/// <summary>
/// Staff identities (<c>users</c>). Their <c>role</c> comes from their memberships
/// (<see cref="TenantRoles.DisplayRole"/>), not from <c>users.role</c>, which the contract step drops.
/// </summary>
public sealed class UserRepository(MySqlConnectionFactory connections) : IUserRepository
{
    // Never password_hash. Memberships count only in an open (active or trial) company.
    private const string Columns = """
        u.id, u.email, u.first_name, u.last_name, u.phone,
        EXISTS (
          SELECT 1 FROM tenant_memberships m JOIN tenants t ON t.id = m.tenant_id
          WHERE m.user_id = u.id AND m.status = 'active' AND t.status IN ('active', 'trial')) AS has_membership,
        (SELECT GROUP_CONCAT(DISTINCT a.role_key)
         FROM tenant_memberships m
         JOIN tenants t ON t.id = m.tenant_id
         JOIN membership_role_assignments a ON a.tenant_id = m.tenant_id AND a.membership_id = m.id
         WHERE m.user_id = u.id AND m.status = 'active' AND t.status IN ('active', 'trial')) AS role_keys
        """;

    public async Task<User?> GetByIdAsync(string id, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        return await FindAsync(connection, id, cancellationToken);
    }

    public async Task<UserCredentials?> GetCredentialsByEmailAsync(string email, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<Row>(new CommandDefinition(
            $"SELECT {Columns}, u.password_hash FROM users u WHERE u.email = @email",
            new { email }, cancellationToken: cancellationToken));

        return row is null ? null : new UserCredentials(ToUser(row), row.PasswordHash!);
    }

    public async Task<User?> UpdateProfileAsync(string id, ProfileChanges changes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(changes);
        await using var connection = await connections.OpenAsync(cancellationToken);

        await connection.ExecuteAsync(new CommandDefinition(
            """
            UPDATE users
            SET first_name = COALESCE(@FirstName, first_name),
                last_name = COALESCE(@LastName, last_name),
                phone = COALESCE(@Phone, phone)
            WHERE id = @id
            """,
            new { id, changes.FirstName, changes.LastName, changes.Phone },
            cancellationToken: cancellationToken));

        return await FindAsync(connection, id, cancellationToken);
    }

    private static async Task<User?> FindAsync(MySqlConnection connection, string id, CancellationToken cancellationToken)
    {
        var row = await connection.QuerySingleOrDefaultAsync<Row>(new CommandDefinition(
            $"SELECT {Columns} FROM users u WHERE u.id = @id", new { id }, cancellationToken: cancellationToken));
        return row is null ? null : ToUser(row);
    }

    private static User ToUser(Row row) => new()
    {
        Id = row.Id,
        Email = row.Email,
        FirstName = row.FirstName,
        LastName = row.LastName,
        Phone = row.Phone,
        Role = TenantRoles.DisplayRole(row.HasMembership, row.RoleKeys?.Split(',') ?? []),
    };

    private sealed record Row
    {
        public required string Id { get; init; }
        public required string Email { get; init; }
        public required string FirstName { get; init; }
        public required string LastName { get; init; }
        public string? Phone { get; init; }
        public bool HasMembership { get; init; }
        public string? RoleKeys { get; init; }
        public string? PasswordHash { get; init; }
    }
}
