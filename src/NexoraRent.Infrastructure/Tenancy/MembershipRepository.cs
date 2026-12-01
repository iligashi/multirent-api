using Dapper;
using NexoraRent.Core.Tenancy;
using NexoraRent.Infrastructure.Data;

namespace NexoraRent.Infrastructure.Tenancy;

public sealed class MembershipRepository(MySqlConnectionFactory connections) : IMembershipRepository
{
    public async Task<IReadOnlyList<StaffMembership>> ListActiveAsync(string userId, CancellationToken cancellationToken)
    {
        // One row per role; a membership without roles still appears once (role_key NULL).
        const string sql = """
            SELECT m.id AS membership_id, m.tenant_id, a.role_key
            FROM tenant_memberships m
            JOIN tenants t ON t.id = m.tenant_id
            LEFT JOIN membership_role_assignments a ON a.tenant_id = m.tenant_id AND a.membership_id = m.id
            WHERE m.user_id = @userId AND m.status = 'active' AND t.status IN ('active', 'trial')
            ORDER BY m.tenant_id, a.role_key
            """;

        await using var connection = await connections.OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<Row>(new CommandDefinition(sql, new { userId }, cancellationToken: cancellationToken));
        return rows
            .GroupBy(row => (row.MembershipId, row.TenantId))
            .Select(group => new StaffMembership(
                group.Key.MembershipId,
                group.Key.TenantId,
                group.Select(row => row.RoleKey).OfType<string>().ToList()))
            .ToList();
    }

    private sealed class Row
    {
        public string MembershipId { get; init; } = string.Empty;
        public string TenantId { get; init; } = string.Empty;
        public string? RoleKey { get; init; }
    }
}
