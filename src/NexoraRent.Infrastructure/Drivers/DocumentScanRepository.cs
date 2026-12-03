using Dapper;
using MySqlConnector;
using NexoraRent.Core.Drivers;
using NexoraRent.Infrastructure.Data;

namespace NexoraRent.Infrastructure.Drivers;

/// <summary>
/// The rows of driver document scans (ADR 15); the bytes are in <see cref="IDocumentStorage"/>.
/// Every statement is scoped by tenant and by the driver's rental.
/// </summary>
public sealed class DocumentScanRepository(MySqlConnectionFactory connections) : IDocumentScanRepository
{
    private const string SelectScans = """
        SELECT s.id AS Id, s.driver_id AS DriverId, s.kind AS Kind, s.byte_size AS ByteSize,
               s.uploaded_by AS UploadedBy, u.email AS UploadedByEmail, s.created_at AS CreatedAt
        FROM driver_document_scans s
        LEFT JOIN users u ON u.id = s.uploaded_by
        """;

    // As the driver retention (RentalDriverRepository): the clock starts when a rental closes.
    private static readonly string[] NeverRanStatuses = ["cancelled", "rejected", "expired"];

    public async Task<bool> IsEnabledAsync(string tenantId, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        return await IsEnabledAsync(connection, null, tenantId, cancellationToken);
    }

    public async Task<IReadOnlyList<DocumentScan>?> ListAsync(string tenantId, string reservationId, string driverId, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        if (!await DriverExistsAsync(connection, null, tenantId, reservationId, driverId, lockRow: false, cancellationToken))
        {
            return null;
        }

        var rows = await connection.QueryAsync<DocumentScan>(new CommandDefinition(
            $"{SelectScans} WHERE s.tenant_id = @tenantId AND s.driver_id = @driverId ORDER BY s.created_at DESC, s.id",
            new { tenantId, driverId }, cancellationToken: cancellationToken));
        return rows.AsList();
    }

    public async Task<ScanWrite> AddAsync(string tenantId, string reservationId, string driverId, NewDocumentScan scan, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scan);
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        // The driver row is locked, so two uploads cannot both pass the count below.
        if (!await DriverExistsAsync(connection, transaction, tenantId, reservationId, driverId, lockRow: true, cancellationToken))
        {
            return new ScanWrite(ScanWriteStatus.DriverNotFound);
        }

        if (!await IsEnabledAsync(connection, transaction, tenantId, cancellationToken))
        {
            return new ScanWrite(ScanWriteStatus.Disabled);
        }

        var count = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM driver_document_scans WHERE tenant_id = @tenantId AND driver_id = @driverId",
            new { tenantId, driverId }, transaction, cancellationToken: cancellationToken));
        if (count >= DocumentScanRules.MaxPerDriver)
        {
            return new ScanWrite(ScanWriteStatus.TooMany);
        }

        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO driver_document_scans (id, tenant_id, reservation_id, driver_id, kind, object_key, byte_size, sha256, uploaded_by)
            VALUES (@Id, @tenantId, @reservationId, @driverId, @Kind, @ObjectKey, @ByteSize, @Sha256, @UploadedBy)
            """,
            new { scan.Id, tenantId, reservationId, driverId, scan.Kind, scan.ObjectKey, scan.ByteSize, scan.Sha256, scan.UploadedBy },
            transaction, cancellationToken: cancellationToken));

        var saved = await connection.QuerySingleAsync<DocumentScan>(new CommandDefinition(
            $"{SelectScans} WHERE s.tenant_id = @tenantId AND s.id = @id", new { tenantId, id = scan.Id }, transaction, cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
        return new ScanWrite(ScanWriteStatus.Saved, saved);
    }

    public async Task<StoredScanObject?> FindAsync(string tenantId, string reservationId, string driverId, string scanId, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        return await connection.QuerySingleOrDefaultAsync<StoredScanObject>(new CommandDefinition("""
            SELECT tenant_id AS TenantId, id AS Id, object_key AS ObjectKey FROM driver_document_scans
            WHERE tenant_id = @tenantId AND reservation_id = @reservationId AND driver_id = @driverId AND id = @scanId
            """,
            new { tenantId, reservationId, driverId, scanId }, cancellationToken: cancellationToken));
    }

    public async Task<IReadOnlyList<StoredScanObject>> ListObjectsAsync(string tenantId, string reservationId, string driverId, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<StoredScanObject>(new CommandDefinition("""
            SELECT tenant_id AS TenantId, id AS Id, object_key AS ObjectKey FROM driver_document_scans
            WHERE tenant_id = @tenantId AND reservation_id = @reservationId AND driver_id = @driverId
            """,
            new { tenantId, reservationId, driverId }, cancellationToken: cancellationToken));
        return rows.AsList();
    }

    public async Task<IReadOnlyList<StoredScanObject>> ListExpiredAsync(DateTime closedBefore, int limit, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<StoredScanObject>(new CommandDefinition("""
            SELECT s.tenant_id AS TenantId, s.id AS Id, s.object_key AS ObjectKey
            FROM driver_document_scans s
            JOIN rental_drivers d ON d.tenant_id = s.tenant_id AND d.id = s.driver_id
            JOIN reservations r ON r.tenant_id = s.tenant_id AND r.id = s.reservation_id
            WHERE d.retention_hold = FALSE
              AND r.updated_at < @closedBefore
              AND (r.status IN @neverRan OR (r.status = 'completed' AND r.dropoff_date < @closedBefore))
            ORDER BY s.created_at, s.id
            LIMIT @limit
            """,
            new { closedBefore, neverRan = NeverRanStatuses, limit }, cancellationToken: cancellationToken));
        return rows.AsList();
    }

    public async Task DeleteAsync(string tenantId, string scanId, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM driver_document_scans WHERE tenant_id = @tenantId AND id = @scanId",
            new { tenantId, scanId }, cancellationToken: cancellationToken));
    }

    private static async Task<bool> IsEnabledAsync(MySqlConnection connection, MySqlTransaction? transaction, string tenantId, CancellationToken cancellationToken) =>
        DocumentScanRules.IsEnabled(await connection.QuerySingleOrDefaultAsync<string?>(new CommandDefinition(
            "SELECT value FROM settings WHERE tenant_id = @tenantId AND `key` = @key",
            new { tenantId, key = DocumentScanRules.SettingKey }, transaction, cancellationToken: cancellationToken)));

    private static async Task<bool> DriverExistsAsync(
        MySqlConnection connection, MySqlTransaction? transaction, string tenantId, string reservationId, string driverId, bool lockRow, CancellationToken cancellationToken) =>
        await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
            $"SELECT id FROM rental_drivers WHERE tenant_id = @tenantId AND reservation_id = @reservationId AND id = @driverId{(lockRow ? " FOR UPDATE" : "")}",
            new { tenantId, reservationId, driverId }, transaction, cancellationToken: cancellationToken)) is not null;
}
