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

    public async Task<IReadOnlyList<StaffCompany>> ListCompaniesAsync(string userId, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT t.id, t.slug, t.name, t.status, a.role_key
            FROM tenant_memberships m
            JOIN tenants t ON t.id = m.tenant_id
            LEFT JOIN membership_role_assignments a ON a.tenant_id = m.tenant_id AND a.membership_id = m.id
            WHERE m.user_id = @userId AND m.status = 'active' AND t.status IN ('active', 'trial')
            ORDER BY t.name, t.id, a.role_key
            """;

        await using var connection = await connections.OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<CompanyRow>(new CommandDefinition(sql, new { userId }, cancellationToken: cancellationToken));
        return rows
            .GroupBy(row => (row.Id, row.Slug, row.Name, row.Status))
            .Select(group => new StaffCompany(
                group.Key.Id, group.Key.Slug, group.Key.Name, group.Key.Status,
                group.Select(row => row.RoleKey).OfType<string>().ToList()))
            .ToList();
    }

    private sealed class CompanyRow
    {
        public string Id { get; init; } = string.Empty;
        public string Slug { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public string Status { get; init; } = string.Empty;
        public string? RoleKey { get; init; }
    }

    private sealed class Row
    {
        public string MembershipId { get; init; } = string.Empty;
        public string TenantId { get; init; } = string.Empty;
        public string? RoleKey { get; init; }
    }
}
