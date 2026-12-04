using Dapper;
using NexoraRent.Core.Tenancy;
using NexoraRent.Infrastructure.Data;

namespace NexoraRent.Infrastructure.Tenancy;

public sealed class BranchScopeRepository(MySqlConnectionFactory connections) : IBranchScopeRepository
{
    public async Task<bool> ReservationInScopeAsync(string tenantId, string reservationId, IReadOnlyList<string> branchIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(branchIds);
        if (branchIds.Count == 0)
        {
            return false;
        }

        // Dapper expands an array for IN; a list type would be bound through the JSON handler.
        const string sql = """
            SELECT EXISTS (
              SELECT 1 FROM reservations
              WHERE tenant_id = @tenantId AND id = @reservationId
                AND (pickup_location IN @branchIds OR dropoff_location IN @branchIds))
            """;
        await using var connection = await connections.OpenAsync(cancellationToken);
        return await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            sql, new { tenantId, reservationId, branchIds = branchIds.ToArray() }, cancellationToken: cancellationToken)) != 0;
    }
}
