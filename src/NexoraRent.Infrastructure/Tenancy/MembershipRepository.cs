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
            ORDER BY m.tenant_id, a.role_key;
            """ + ScopeSql;

        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var results = await connection.QueryMultipleAsync(new CommandDefinition(sql, new { userId }, cancellationToken: cancellationToken));
        var rows = await results.ReadAsync<Row>();
        var scopes = await ReadScopesAsync(results);
        return rows
            .GroupBy(row => (row.MembershipId, row.TenantId))
            .Select(group =>
            {
                var roles = group.Select(row => row.RoleKey).OfType<string>().ToList();
                return new StaffMembership(group.Key.MembershipId, group.Key.TenantId, roles, BranchScopes.Effective(roles, [.. scopes[group.Key.TenantId]]));
            })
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
            ORDER BY t.name, t.id, a.role_key;
            """ + ScopeSql;

        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var results = await connection.QueryMultipleAsync(new CommandDefinition(sql, new { userId }, cancellationToken: cancellationToken));
        var rows = await results.ReadAsync<CompanyRow>();
        var scopes = await ReadScopesAsync(results);
        return rows
            .GroupBy(row => (row.Id, row.Slug, row.Name, row.Status))
            .Select(group =>
            {
                var roles = group.Select(row => row.RoleKey).OfType<string>().ToList();
                return new StaffCompany(
                    group.Key.Id, group.Key.Slug, group.Key.Name, group.Key.Status, roles, BranchScopes.Effective(roles, [.. scopes[group.Key.Id]]));
            })
            .ToList();
    }

    /// <summary>The branch scope rows of the user's active memberships (ADR 18), one membership per company.</summary>
    private const string ScopeSql = """

        SELECT s.tenant_id, s.branch_id
        FROM membership_branch_scopes s
        JOIN tenant_memberships m ON m.tenant_id = s.tenant_id AND m.id = s.membership_id
        WHERE m.user_id = @userId AND m.status = 'active'
        ORDER BY s.tenant_id, s.branch_id;
        """;

    private static async Task<ILookup<string, string>> ReadScopesAsync(SqlMapper.GridReader results) =>
        (await results.ReadAsync<ScopeRow>()).ToLookup(row => row.TenantId, row => row.BranchId, StringComparer.Ordinal);

    private sealed class ScopeRow
    {
        public string TenantId { get; init; } = string.Empty;
        public string BranchId { get; init; } = string.Empty;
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
