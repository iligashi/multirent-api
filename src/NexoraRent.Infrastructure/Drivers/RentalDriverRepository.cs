using Dapper;
using MySqlConnector;
using NexoraRent.Core.Drivers;
using NexoraRent.Infrastructure.Data;

namespace NexoraRent.Infrastructure.Drivers;

/// <summary>
/// The drivers of a rental and their documents (ADR 12). Each save checks the driver against the
/// rental's dates and stores the result and who checked. Every statement is scoped by tenant, and
/// the reservation row is locked while its drivers change, so two staff members cannot both add
/// a primary driver.
/// </summary>
public sealed class RentalDriverRepository(MySqlConnectionFactory connections, TimeProvider time) : IRentalDriverRepository
{
    private const string SelectDrivers = """
        SELECT d.id AS Id, d.reservation_id AS ReservationId, d.is_primary AS IsPrimary, d.full_name AS FullName,
        d.date_of_birth AS DateOfBirth, d.licence_number AS LicenceNumber, d.licence_country AS LicenceCountry,
        d.licence_categories AS LicenceCategories, d.licence_issued_on AS LicenceIssuedOn, d.licence_expires_on AS LicenceExpiresOn,
        d.id_document_type AS IdDocumentType, d.id_document_number AS IdDocumentNumber, d.id_document_expires_on AS IdDocumentExpiresOn,
        d.check_result AS CheckResult, d.check_failures AS CheckFailures, d.checked_by AS CheckedBy, u.email AS CheckedByEmail,
        d.checked_at AS CheckedAt, d.retention_hold AS RetentionHold, d.purged_at AS PurgedAt
        FROM rental_drivers d
        LEFT JOIN users u ON u.id = d.checked_by
        """;

    // The retention clock (ADR 12) starts when a rental closes: a completed one at its return, a
    // cancelled, rejected or expired one when it was closed, however far off its planned dates were.
    // updated_at stands in for the close time; it can only be later, so nothing goes early.
    private static readonly string[] NeverRanStatuses = ["cancelled", "rejected", "expired"];

    public async Task<RentalDrivers?> ListAsync(string tenantId, string reservationId, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        var reservation = await connection.QuerySingleOrDefaultAsync<ReservationRow>(new CommandDefinition(
            "SELECT status AS Status, pickup_date AS PickupDate, dropoff_date AS DropoffDate FROM reservations WHERE tenant_id = @tenantId AND id = @reservationId",
            new { tenantId, reservationId }, cancellationToken: cancellationToken));
        if (reservation is null)
        {
            return null;
        }

        var drivers = await LoadAsync(connection, null, tenantId, reservationId, cancellationToken);
        var problems = DriverChecks.PickupProblems(drivers, DriverChecks.Day(reservation.PickupDate), DriverChecks.Day(reservation.DropoffDate), DriverCheckRules.Default);
        return new RentalDrivers(reservationId, reservation.Status, problems.Count == 0, problems, drivers);
    }

    public Task<DriverWrite> AddAsync(string tenantId, string reservationId, DriverDocuments driver, string staffUserId, CancellationToken cancellationToken) =>
        SaveAsync(tenantId, reservationId, driverId: null, driver, staffUserId, cancellationToken);

    public Task<DriverWrite> UpdateAsync(
        string tenantId, string reservationId, string driverId, DriverDocuments driver, string staffUserId, CancellationToken cancellationToken) =>
        SaveAsync(tenantId, reservationId, driverId, driver, staffUserId, cancellationToken);

    public async Task<DriverWriteStatus> RemoveAsync(string tenantId, string reservationId, string driverId, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        if (!await ReservationExistsAsync(connection, null, tenantId, reservationId, cancellationToken))
        {
            return DriverWriteStatus.ReservationNotFound;
        }

        var removed = await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM rental_drivers WHERE tenant_id = @tenantId AND reservation_id = @reservationId AND id = @driverId",
            new { tenantId, reservationId, driverId }, cancellationToken: cancellationToken));
        return removed == 0 ? DriverWriteStatus.DriverNotFound : DriverWriteStatus.Saved;
    }

    public async Task<DriverWrite> SetRetentionHoldAsync(string tenantId, string reservationId, string driverId, bool hold, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        if (!await ReservationExistsAsync(connection, null, tenantId, reservationId, cancellationToken))
        {
            return new DriverWrite(DriverWriteStatus.ReservationNotFound);
        }

        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE rental_drivers SET retention_hold = @hold WHERE tenant_id = @tenantId AND reservation_id = @reservationId AND id = @driverId",
            new { hold, tenantId, reservationId, driverId }, cancellationToken: cancellationToken));
        var saved = await GetAsync(connection, null, tenantId, reservationId, driverId, cancellationToken);
        return saved is null ? new DriverWrite(DriverWriteStatus.DriverNotFound) : new DriverWrite(DriverWriteStatus.Saved, saved);
    }

    public async Task<int> PurgeExpiredAsync(DateTime closedBefore, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        return await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE rental_drivers d
            JOIN reservations r ON r.tenant_id = d.tenant_id AND r.id = d.reservation_id
            SET d.full_name = NULL, d.date_of_birth = NULL, d.licence_number = NULL, d.licence_country = NULL,
                d.licence_categories = NULL, d.licence_issued_on = NULL, d.licence_expires_on = NULL,
                d.id_document_type = NULL, d.id_document_number = NULL, d.id_document_expires_on = NULL,
                d.purged_at = UTC_TIMESTAMP()
            WHERE d.purged_at IS NULL AND d.retention_hold = FALSE
              AND r.updated_at < @closedBefore
              AND (r.status IN @neverRan OR (r.status = 'completed' AND r.dropoff_date < @closedBefore))
            """,
            new { neverRan = NeverRanStatuses, closedBefore }, cancellationToken: cancellationToken));
    }

    private async Task<DriverWrite> SaveAsync(
        string tenantId, string reservationId, string? driverId, DriverDocuments driver, string staffUserId, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var reservation = await connection.QuerySingleOrDefaultAsync<ReservationRow>(new CommandDefinition(
            "SELECT status AS Status, pickup_date AS PickupDate, dropoff_date AS DropoffDate FROM reservations WHERE tenant_id = @tenantId AND id = @reservationId FOR UPDATE",
            new { tenantId, reservationId }, transaction, cancellationToken: cancellationToken));
        if (reservation is null)
        {
            return new DriverWrite(DriverWriteStatus.ReservationNotFound);
        }

        if (driverId is not null)
        {
            var existing = await GetAsync(connection, transaction, tenantId, reservationId, driverId, cancellationToken);
            if (existing is null)
            {
                return new DriverWrite(DriverWriteStatus.DriverNotFound);
            }

            // Removed documents stay removed: a new driver is recorded instead.
            if (existing.PurgedAt is not null)
            {
                return new DriverWrite(DriverWriteStatus.Purged);
            }
        }

        if (driver.IsPrimary && await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
                "SELECT EXISTS (SELECT 1 FROM rental_drivers WHERE tenant_id = @tenantId AND reservation_id = @reservationId AND is_primary AND id <> @self)",
                new { tenantId, reservationId, self = driverId ?? string.Empty }, transaction, cancellationToken: cancellationToken)))
        {
            return new DriverWrite(DriverWriteStatus.PrimaryExists);
        }

        var failures = DriverChecks.Evaluate(
            driver, DriverChecks.Day(reservation.PickupDate), DriverChecks.Day(reservation.DropoffDate), DriverCheckRules.Default);
        var id = driverId ?? Guid.NewGuid().ToString();
        var values = new
        {
            id,
            tenantId,
            reservationId,
            isPrimary = driver.IsPrimary,
            fullName = driver.FullName,
            dateOfBirth = Date(driver.DateOfBirth),
            licenceNumber = driver.LicenceNumber,
            licenceCountry = driver.LicenceCountry,
            licenceCategories = driver.LicenceCategories,
            licenceIssuedOn = Date(driver.LicenceIssuedOn),
            licenceExpiresOn = Date(driver.LicenceExpiresOn),
            idDocumentType = driver.IdDocumentType,
            idDocumentNumber = driver.IdDocumentNumber,
            idDocumentExpiresOn = Date(driver.IdDocumentExpiresOn),
            checkResult = failures.Count == 0 ? "passed" : "failed",
            checkFailures = DriverChecks.ToText(failures),
            checkedBy = staffUserId,
            checkedAt = time.GetUtcNow().UtcDateTime,
        };

        await connection.ExecuteAsync(new CommandDefinition(driverId is null
                ? """
                  INSERT INTO rental_drivers (id, tenant_id, reservation_id, is_primary, full_name, date_of_birth, licence_number, licence_country,
                    licence_categories, licence_issued_on, licence_expires_on, id_document_type, id_document_number, id_document_expires_on,
                    check_result, check_failures, checked_by, checked_at)
                  VALUES (@id, @tenantId, @reservationId, @isPrimary, @fullName, @dateOfBirth, @licenceNumber, @licenceCountry,
                    @licenceCategories, @licenceIssuedOn, @licenceExpiresOn, @idDocumentType, @idDocumentNumber, @idDocumentExpiresOn,
                    @checkResult, @checkFailures, @checkedBy, @checkedAt)
                  """
                : """
                  UPDATE rental_drivers SET is_primary = @isPrimary, full_name = @fullName, date_of_birth = @dateOfBirth,
                    licence_number = @licenceNumber, licence_country = @licenceCountry, licence_categories = @licenceCategories,
                    licence_issued_on = @licenceIssuedOn, licence_expires_on = @licenceExpiresOn, id_document_type = @idDocumentType,
                    id_document_number = @idDocumentNumber, id_document_expires_on = @idDocumentExpiresOn,
                    check_result = @checkResult, check_failures = @checkFailures, checked_by = @checkedBy, checked_at = @checkedAt
                  WHERE tenant_id = @tenantId AND reservation_id = @reservationId AND id = @id
                  """,
                values, transaction, cancellationToken: cancellationToken));

        var saved = await GetAsync(connection, transaction, tenantId, reservationId, id, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new DriverWrite(DriverWriteStatus.Saved, saved);
    }

    private static async Task<bool> ReservationExistsAsync(
        MySqlConnection connection, MySqlTransaction? transaction, string tenantId, string reservationId, CancellationToken cancellationToken) =>
        await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT EXISTS (SELECT 1 FROM reservations WHERE tenant_id = @tenantId AND id = @reservationId)",
            new { tenantId, reservationId }, transaction, cancellationToken: cancellationToken));

    internal static async Task<IReadOnlyList<RentalDriver>> LoadAsync(
        MySqlConnection connection, MySqlTransaction? transaction, string tenantId, string reservationId, CancellationToken cancellationToken) =>
        (await connection.QueryAsync<DriverRow>(new CommandDefinition(
            $"{SelectDrivers} WHERE d.tenant_id = @tenantId AND d.reservation_id = @reservationId ORDER BY d.is_primary DESC, d.created_at",
            new { tenantId, reservationId }, transaction, cancellationToken: cancellationToken)))
        .Select(row => row.ToDriver())
        .ToList();

    private static async Task<RentalDriver?> GetAsync(
        MySqlConnection connection, MySqlTransaction? transaction, string tenantId, string reservationId, string driverId, CancellationToken cancellationToken) =>
        (await connection.QuerySingleOrDefaultAsync<DriverRow>(new CommandDefinition(
            $"{SelectDrivers} WHERE d.tenant_id = @tenantId AND d.reservation_id = @reservationId AND d.id = @driverId",
            new { tenantId, reservationId, driverId }, transaction, cancellationToken: cancellationToken)))?.ToDriver();

    private static DateTime Date(DateOnly date) => date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);

    private sealed class ReservationRow
    {
        public string Status { get; init; } = string.Empty;
        public DateTime PickupDate { get; init; }
        public DateTime DropoffDate { get; init; }
    }

    private sealed class DriverRow
    {
        public string Id { get; init; } = string.Empty;
        public string ReservationId { get; init; } = string.Empty;
        public bool IsPrimary { get; init; }
        public string? FullName { get; init; }
        public DateTime? DateOfBirth { get; init; }
        public string? LicenceNumber { get; init; }
        public string? LicenceCountry { get; init; }
        public string? LicenceCategories { get; init; }
        public DateTime? LicenceIssuedOn { get; init; }
        public DateTime? LicenceExpiresOn { get; init; }
        public string? IdDocumentType { get; init; }
        public string? IdDocumentNumber { get; init; }
        public DateTime? IdDocumentExpiresOn { get; init; }
        public string CheckResult { get; init; } = string.Empty;
        public IReadOnlyList<string> CheckFailures { get; init; } = [];
        public string? CheckedBy { get; init; }
        public string? CheckedByEmail { get; init; }
        public DateTime CheckedAt { get; init; }
        public bool RetentionHold { get; init; }
        public DateTime? PurgedAt { get; init; }

        public RentalDriver ToDriver() => new()
        {
            Id = Id,
            ReservationId = ReservationId,
            IsPrimary = IsPrimary,
            FullName = FullName,
            DateOfBirth = Day(DateOfBirth),
            LicenceNumber = LicenceNumber,
            LicenceCountry = LicenceCountry,
            LicenceCategories = LicenceCategories,
            LicenceIssuedOn = Day(LicenceIssuedOn),
            LicenceExpiresOn = Day(LicenceExpiresOn),
            IdDocumentType = IdDocumentType,
            IdDocumentNumber = IdDocumentNumber,
            IdDocumentExpiresOn = Day(IdDocumentExpiresOn),
            CheckResult = CheckResult,
            CheckFailures = CheckFailures,
            CheckedBy = CheckedBy,
            CheckedByEmail = CheckedByEmail,
            CheckedAt = DateTime.SpecifyKind(CheckedAt, DateTimeKind.Utc),
            RetentionHold = RetentionHold,
            PurgedAt = PurgedAt is { } purged ? DateTime.SpecifyKind(purged, DateTimeKind.Utc) : null,
        };

        private static DateOnly? Day(DateTime? value) => value is { } date ? DateOnly.FromDateTime(date) : null;
    }
}
