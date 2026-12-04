using Dapper;
using MySqlConnector;
using NexoraRent.Core;
using NexoraRent.Core.Deliveries;
using NexoraRent.Core.Tenancy;
using NexoraRent.Infrastructure.Data;

namespace NexoraRent.Infrastructure.Deliveries;

/// <summary>Mirrors <c>server/src/routes/admin.delivery.routes.js</c> in the Express API.</summary>
public sealed class DeliveryRepository(MySqlConnectionFactory connections) : IDeliveryRepository
{
    private const string DeliveryColumns =
        """
        da.id, da.reservation_id, da.driver_id, da.type, da.status, da.pickup_lat, da.pickup_lng,
        da.destination_lat, da.destination_lng, da.destination_address, da.started_at, da.completed_at,
        da.estimated_arrival, da.notes, da.created_at,
        CONCAT(d.first_name, ' ', d.last_name) AS driver_name
        """;


    private const string ReservationJoin = "JOIN reservations r ON r.tenant_id = da.tenant_id AND r.id = da.reservation_id";

    private const string LocationColumns = "lat, lng, speed, heading, recorded_at";

    // A driver is a staff user whose active membership in the tenant holds one of the driver roles
    // (TenantRoles.Drivers): roles belong to a membership, so they say which company one drives for.
    private const string TenantDriverSql = """
        SELECT DISTINCT u.id, u.first_name, u.last_name, u.phone
        FROM users u
        JOIN tenant_memberships m ON m.user_id = u.id AND m.tenant_id = @tenantId AND m.status = 'active'
        JOIN membership_role_assignments a ON a.tenant_id = m.tenant_id AND a.membership_id = m.id
        WHERE a.role_key IN @driverRoles
        """;

    // An array, so Dapper expands it into IN (...): IReadOnlyList<string> maps to JSON (JsonStringListHandler).
    private static readonly string[] DriverRoles = [.. TenantRoles.Drivers];

    public async Task<DeliveryPage> ListAsync(string tenantId, string? status, IReadOnlyList<string>? branchIds, Paging paging, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(paging);
        var where = "WHERE da.tenant_id = @tenantId"
            + (status is null ? "" : " AND da.status = @status")
            + (branchIds is null ? "" : $" AND {BranchScopeSql.Reservation("r")}");
        var parameters = new { tenantId, status, branchIds = BranchScopeSql.Parameter(branchIds), paging.Limit, paging.Offset };

        await using var connection = await connections.OpenAsync(cancellationToken);

        // The id breaks ties between deliveries made in the same second, so pages do not overlap.
        var rows = await connection.QueryAsync<DeliveryListItem>(new CommandDefinition(
            $"""
            SELECT {DeliveryColumns}, d.phone AS driver_phone,
                   r.reservation_no,
                   COALESCE(r.guest_name, CONCAT(u.first_name, ' ', u.last_name)) AS customer_name,
                   COALESCE(r.guest_phone, u.phone) AS customer_phone,
                   CONCAT(c.brand, ' ', c.model) AS car_name
            FROM delivery_assignments da
            JOIN users d ON d.id = da.driver_id
            {ReservationJoin}
            LEFT JOIN customer_accounts u ON u.tenant_id = r.tenant_id AND u.id = r.customer_account_id
            JOIN cars c ON c.tenant_id = r.tenant_id AND c.id = r.car_id
            {where}
            ORDER BY da.created_at DESC, da.id
            LIMIT @Limit OFFSET @Offset
            """,
            parameters,
            cancellationToken: cancellationToken));
        var total = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            $"SELECT COUNT(*) FROM delivery_assignments da {ReservationJoin} {where}", parameters, cancellationToken: cancellationToken));

        return new DeliveryPage([.. rows], total);
    }

    public async Task<IReadOnlyList<DeliveryDriver>> ListDriversAsync(string tenantId, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<DeliveryDriver>(new CommandDefinition(
            $"SELECT d.id, d.first_name, d.last_name, d.phone FROM ({TenantDriverSql}) d ORDER BY d.first_name, d.id",
            new { tenantId, driverRoles = DriverRoles },
            cancellationToken: cancellationToken));
        return [.. rows];
    }

    public async Task<IReadOnlyList<DeliveryReservationOption>> ListReservationsAsync(string tenantId, IReadOnlyList<string>? branchIds, CancellationToken cancellationToken)
    {
        var scope = branchIds is null ? "" : $"AND {BranchScopeSql.Reservation("r")}";

        // Express selects r.return_date, a column reservations never had, so its route always fails;
        // the return date is dropoff_date, sent under the name Express meant to use.
        await using var connection = await connections.OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<DeliveryReservationOption>(new CommandDefinition(
            $"""
            SELECT r.id, r.reservation_no,
                   COALESCE(r.guest_name, CONCAT(u.first_name, ' ', u.last_name)) AS customer_name,
                   CONCAT(c.brand, ' ', c.model) AS car_name,
                   r.pickup_date, r.dropoff_date AS return_date
            FROM reservations r
            LEFT JOIN customer_accounts u ON u.tenant_id = r.tenant_id AND u.id = r.customer_account_id
            JOIN cars c ON c.tenant_id = r.tenant_id AND c.id = r.car_id
            WHERE r.tenant_id = @tenantId AND r.status IN ('confirmed', 'active') {scope}
            ORDER BY r.pickup_date DESC, r.id
            """,
            new { tenantId, branchIds = BranchScopeSql.Parameter(branchIds) },
            cancellationToken: cancellationToken));
        return [.. rows];
    }

    public async Task<DeliveryWrite> CreateAsync(string tenantId, NewDelivery delivery, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        await using var connection = await connections.OpenAsync(cancellationToken);

        // Express takes any user id; only the users GET /drivers offers can be given a delivery.
        var isDriver = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            $"SELECT COUNT(*) FROM ({TenantDriverSql}) d WHERE d.id = @DriverId",
            new { tenantId, delivery.DriverId, driverRoles = DriverRoles },
            cancellationToken: cancellationToken)) > 0;
        if (!isDriver)
        {
            return new DeliveryWrite(DeliveryWriteStatus.DriverNotFound);
        }

        if (!await TenantReferences.ReservationExistsAsync(connection, tenantId, delivery.ReservationId, cancellationToken))
        {
            return new DeliveryWrite(DeliveryWriteStatus.ReservationNotFound);
        }

        var id = Guid.NewGuid().ToString();
        try
        {
            await connection.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO delivery_assignments (id, tenant_id, reservation_id, driver_id, type, destination_lat, destination_lng, destination_address, notes)
                VALUES (@id, @tenantId, @ReservationId, @DriverId, @Type, @DestinationLat, @DestinationLng, @DestinationAddress, @Notes)
                """,
                new
                {
                    id,
                    tenantId,
                    delivery.ReservationId,
                    delivery.DriverId,
                    delivery.Type,
                    delivery.DestinationLat,
                    delivery.DestinationLng,
                    delivery.DestinationAddress,
                    delivery.Notes,
                },
                cancellationToken: cancellationToken));
        }
        catch (MySqlException exception) when (exception.ErrorCode == MySqlErrorCode.NoReferencedRow2)
        {
            // The driver was checked above, so a missing row is the reservation (or a driver deleted since).
            return new DeliveryWrite(exception.Message.Contains("`driver_id`", StringComparison.Ordinal)
                ? DeliveryWriteStatus.DriverNotFound
                : DeliveryWriteStatus.ReservationNotFound);
        }

        var created = await connection.QuerySingleAsync<DeliveryAssignment>(new CommandDefinition(
            $"SELECT {DeliveryColumns} FROM delivery_assignments da JOIN users d ON d.id = da.driver_id WHERE da.tenant_id = @tenantId AND da.id = @id",
            new { tenantId, id },
            cancellationToken: cancellationToken));
        return new DeliveryWrite(DeliveryWriteStatus.Saved, created);
    }

    public async Task<DeliveryWithDriverPhone?> UpdateStatusAsync(string tenantId, string id, string status, CancellationToken cancellationToken)
    {
        // Fixed SQL per status; only the values are parameters.
        var stamp = status switch
        {
            DeliveryValues.EnRoute => ", started_at = NOW()",
            DeliveryValues.Completed => ", completed_at = NOW()",
            _ => "",
        };

        await using var connection = await connections.OpenAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            $"UPDATE delivery_assignments SET status = @status{stamp} WHERE tenant_id = @tenantId AND id = @id", new { tenantId, id, status }, cancellationToken: cancellationToken));

        return await connection.QuerySingleOrDefaultAsync<DeliveryWithDriverPhone>(new CommandDefinition(
            $"SELECT {DeliveryColumns}, d.phone AS driver_phone FROM delivery_assignments da JOIN users d ON d.id = da.driver_id WHERE da.tenant_id = @tenantId AND da.id = @id",
            new { tenantId, id },
            cancellationToken: cancellationToken));
    }

    public async Task<bool> AddLocationAsync(string tenantId, string id, NewDriverLocation location, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(location);
        await using var connection = await connections.OpenAsync(cancellationToken);

        // One statement: the position is filed under the delivery's driver, or nothing is inserted.
        var inserted = await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO driver_locations (id, tenant_id, driver_id, assignment_id, lat, lng, speed, heading)
            SELECT @locationId, tenant_id, driver_id, id, @Lat, @Lng, @Speed, @Heading
            FROM delivery_assignments WHERE tenant_id = @tenantId AND id = @id
            """,
            new { locationId = Guid.NewGuid().ToString(), tenantId, id, location.Lat, location.Lng, location.Speed, location.Heading },
            cancellationToken: cancellationToken));
        return inserted > 0;
    }

    public async Task<IReadOnlyList<DriverLocation>> ListLocationsAsync(string tenantId, string id, int limit, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);

        // The id breaks ties between positions sent in the same second.
        var rows = await connection.QueryAsync<DriverLocation>(new CommandDefinition(
            $"SELECT {LocationColumns} FROM driver_locations WHERE tenant_id = @tenantId AND assignment_id = @id ORDER BY recorded_at DESC, id DESC LIMIT @limit",
            new { tenantId, id, limit },
            cancellationToken: cancellationToken));
        return [.. rows];
    }
}
