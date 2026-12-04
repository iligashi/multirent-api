using Dapper;
using NexoraRent.Core.Tenancy;
using NexoraRent.Infrastructure.Data;

namespace NexoraRent.Infrastructure.Tenancy;

public sealed class BranchScopeRepository(MySqlConnectionFactory connections) : IBranchScopeRepository
{
    public Task<bool> ReservationInScopeAsync(string tenantId, string reservationId, IReadOnlyList<string> branchIds, CancellationToken cancellationToken) =>
        ExistsAsync(
            $"SELECT 1 FROM reservations r WHERE r.tenant_id = @tenantId AND r.id = @id AND {BranchScopeSql.Reservation("r")}",
            tenantId, reservationId, branchIds, cancellationToken);

    public Task<bool> CarInScopeAsync(string tenantId, string carId, IReadOnlyList<string> branchIds, CancellationToken cancellationToken) =>
        ExistsAsync(
            $"SELECT 1 FROM cars c WHERE c.tenant_id = @tenantId AND c.id = @id AND {BranchScopeSql.Car("c")}",
            tenantId, carId, branchIds, cancellationToken);

    public Task<bool> DeliveryInScopeAsync(string tenantId, string deliveryId, IReadOnlyList<string> branchIds, CancellationToken cancellationToken) =>
        ExistsAsync(
            $"""
            SELECT 1 FROM delivery_assignments da
            JOIN reservations r ON r.tenant_id = da.tenant_id AND r.id = da.reservation_id
            WHERE da.tenant_id = @tenantId AND da.id = @id AND {BranchScopeSql.Reservation("r")}
            """,
            tenantId, deliveryId, branchIds, cancellationToken);

    private async Task<bool> ExistsAsync(string query, string tenantId, string id, IReadOnlyList<string> branchIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(branchIds);
        if (branchIds.Count == 0)
        {
            return false;
        }

        await using var connection = await connections.OpenAsync(cancellationToken);
        return await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            $"SELECT EXISTS ({query})",
            new { tenantId, id, branchIds = BranchScopeSql.Parameter(branchIds) },
            cancellationToken: cancellationToken)) != 0;
    }
}
