using Dapper;
using MySqlConnector;

namespace NexoraRent.Infrastructure.Data;

/// <summary>
/// Checks that an id taken from a request names a row of the request's tenant before it is stored
/// as a reference. The composite foreign keys (ADR 7, 008_tenancy_enforce.sql) refuse such a row
/// anyway; this check turns it into a "not found" for the client instead of a database error.
/// </summary>
internal static class TenantReferences
{
    public static Task<bool> CarExistsAsync(MySqlConnection connection, string tenantId, string carId, CancellationToken cancellationToken) =>
        ExistsAsync(connection, "cars", tenantId, carId, cancellationToken);

    public static Task<bool> BrandExistsAsync(MySqlConnection connection, string tenantId, string brandId, CancellationToken cancellationToken) =>
        ExistsAsync(connection, "brands", tenantId, brandId, cancellationToken);

    public static Task<bool> ReservationExistsAsync(MySqlConnection connection, string tenantId, string reservationId, CancellationToken cancellationToken) =>
        ExistsAsync(connection, "reservations", tenantId, reservationId, cancellationToken);

    public static Task<bool> MaintenanceTypeExistsAsync(MySqlConnection connection, string tenantId, string typeId, CancellationToken cancellationToken) =>
        ExistsAsync(connection, "maintenance_types", tenantId, typeId, cancellationToken);

    // `table` is one of the constants above, never request text.
    private static async Task<bool> ExistsAsync(MySqlConnection connection, string table, string tenantId, string id, CancellationToken cancellationToken) =>
        await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            $"SELECT COUNT(*) FROM {table} WHERE tenant_id = @tenantId AND id = @id",
            new { tenantId, id },
            cancellationToken: cancellationToken)) > 0;
}
