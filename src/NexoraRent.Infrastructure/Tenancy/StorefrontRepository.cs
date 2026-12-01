using Dapper;
using NexoraRent.Core.Tenancy;
using NexoraRent.Infrastructure.Data;

namespace NexoraRent.Infrastructure.Tenancy;

public sealed class StorefrontRepository(MySqlConnectionFactory connections) : IStorefrontRepository
{
    public async Task<StorefrontTenant?> FindByHostAsync(string host, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        // uq_tenant_domains_host: one row at most.
        return await connection.QuerySingleOrDefaultAsync<StorefrontTenant>(new CommandDefinition("""
            SELECT d.tenant_id AS TenantId, d.brand_id AS BrandId
            FROM tenant_domains d
            JOIN tenants t ON t.id = d.tenant_id
            JOIN brands b ON b.tenant_id = d.tenant_id AND b.id = d.brand_id
            WHERE d.host = @host AND d.verified_at IS NOT NULL
              AND t.status IN ('trial', 'active') AND b.status = 'active'
            """, new { host }, cancellationToken: cancellationToken));
    }
}
