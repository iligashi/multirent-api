using Dapper;
using MySqlConnector;
using NexoraRent.Core.Reservations;
using NexoraRent.Infrastructure.Data;

namespace NexoraRent.Infrastructure.Reservations;

/// <summary>
/// Reservations for customers. The SQL and the locking mirror
/// <c>server/src/routes/reservations.routes.js</c> and <c>createReservation</c>
/// in <c>server/src/services/reservations.js</c>, so Express and this API can
/// take bookings at the same time without double-booking a car.
/// </summary>
public sealed class ReservationRepository(MySqlConnectionFactory connections, TimeProvider time) : IReservationRepository
{
    private const string Columns = ReservationSql.Columns;

    private const string WithCar = """
        c.brand, c.model, c.slug,
        pl.name AS pickup_location_name, dl.name AS dropoff_location_name
        FROM reservations r
        JOIN cars c ON c.tenant_id = r.tenant_id AND c.id = r.car_id
        LEFT JOIN locations pl ON pl.tenant_id = r.tenant_id AND pl.id = r.pickup_location
        LEFT JOIN locations dl ON dl.tenant_id = r.tenant_id AND dl.id = r.dropoff_location
        """;

    public async Task<Reservation> CreateAsync(string tenantId, NewReservation reservation, string? customerAccountId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reservation);
        await using var connection = await connections.OpenAsync(cancellationToken);
        return await CarReservationLock.RunAsync(connection, reservation.CarId, async () =>
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            var created = await InsertAsync(connection, transaction, tenantId, reservation, customerAccountId, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return created;
        }, cancellationToken);
    }

    private async Task<Reservation> InsertAsync(
        MySqlConnection connection, MySqlTransaction transaction, string tenantId, NewReservation request, string? customerAccountId, CancellationToken cancellationToken)
    {
        var carId = request.CarId;
        var pickup = request.Period.Pickup;
        var dropoff = request.Period.Dropoff;

        var car = await connection.QuerySingleOrDefaultAsync<CarRow>(Command(
            """
            SELECT COALESCE(bp.price_per_day, c.price_per_day) AS price_per_day, c.is_available
            FROM cars c
            LEFT JOIN brand_car_prices bp ON bp.tenant_id = c.tenant_id AND bp.car_id = c.id AND bp.brand_id = @brandId
            WHERE c.tenant_id = @tenantId AND c.id = @carId
            FOR UPDATE
            """, new { tenantId, carId, brandId = request.BrandId }));
        if (car is null)
        {
            throw new ReservationException(ReservationFailure.NotFound, "Car not found");
        }

        if (!car.IsAvailable)
        {
            throw new ReservationException(ReservationFailure.Conflict, "Car is not available");
        }

        var overlap = await connection.QueryFirstOrDefaultAsync<string>(Command("""
            SELECT id FROM reservations
            WHERE tenant_id = @tenantId AND car_id = @carId AND status IN ('pending', 'confirmed', 'active')
              AND pickup_date < @dropoff AND dropoff_date > @pickup
            LIMIT 1 FOR UPDATE
            """, new { tenantId, carId, pickup, dropoff }));
        if (overlap is not null)
        {
            throw new ReservationException(ReservationFailure.Conflict, "Car is not available for selected dates");
        }

        var activeLocations = (await connection.QueryAsync<string>(Command(
            "SELECT id FROM locations WHERE tenant_id = @tenantId AND is_active = true AND (id = @pickupLocation OR id = @dropoffLocation)",
            new { tenantId, pickupLocation = request.PickupLocation, dropoffLocation = request.DropoffLocation })))
            .ToHashSet(StringComparer.Ordinal);
        if (!activeLocations.Contains(request.PickupLocation) || !activeLocations.Contains(request.DropoffLocation))
        {
            throw new ReservationException(ReservationFailure.Invalid, "Pickup and dropoff locations must be active");
        }

        var days = ReservationPricing.RentalDays(request.Period);
        var multiplier = await connection.QueryFirstOrDefaultAsync<decimal?>(Command("""
            SELECT multiplier FROM seasonal_pricing
            WHERE tenant_id = @tenantId AND car_id = @carId AND start_date <= DATE(@pickup) AND end_date >= DATE(@dropoff)
            LIMIT 1
            """, new { tenantId, carId, pickup, dropoff }));
        var dailyRate = ReservationPricing.ChargedDailyRate(car.PricePerDay, multiplier);

        var extras = await PriceExtrasAsync(connection, tenantId, request.Extras, days, Command);
        var extrasTotal = extras.Sum(e => e.Price);

        var id = Guid.NewGuid().ToString();
        await connection.ExecuteAsync(Command("""
            INSERT INTO reservations (id, tenant_id, brand_id, reservation_no, customer_account_id, car_id, pickup_location, dropoff_location,
              pickup_date, dropoff_date, status, total_days, daily_rate, extras_total, total_price,
              guest_name, guest_email, guest_phone, notes, admin_notes)
            VALUES (@id, @tenantId, @brandId, @reservationNo, @customerAccountId, @carId, @pickupLocation, @dropoffLocation,
              @pickup, @dropoff, @status, @days, @dailyRate, @extrasTotal, @totalPrice,
              @guestName, @guestEmail, @guestPhone, @notes, @adminNotes)
            """, new
        {
            id,
            tenantId,
            brandId = request.BrandId,
            reservationNo = ReservationPricing.NewReservationNumber(time.GetUtcNow()),
            customerAccountId,
            carId,
            pickupLocation = request.PickupLocation,
            dropoffLocation = request.DropoffLocation,
            pickup,
            dropoff,
            days,
            dailyRate,
            extrasTotal,
            totalPrice = (dailyRate * days) + extrasTotal,
            guestName = request.GuestName,
            guestEmail = request.GuestEmail,
            guestPhone = request.GuestPhone,
            notes = request.Notes,
            status = request.Status,
            adminNotes = request.AdminNotes,
        }));

        foreach (var extra in extras)
        {
            await connection.ExecuteAsync(Command(
                "INSERT INTO reservation_extras (id, tenant_id, reservation_id, extra_id, quantity, price) VALUES (@lineId, @tenantId, @id, @extraId, @quantity, @price)",
                new { lineId = Guid.NewGuid().ToString(), tenantId, id, extraId = extra.ExtraId, quantity = extra.Quantity, price = extra.Price }));
        }

        return await connection.QuerySingleAsync<Reservation>(Command(
            $"SELECT {Columns} FROM reservations r WHERE r.tenant_id = @tenantId AND r.id = @id", new { tenantId, id }));

        CommandDefinition Command(string sql, object parameters) =>
            new(sql, parameters, transaction, cancellationToken: cancellationToken);
    }

    private static async Task<List<(string ExtraId, int Quantity, decimal Price)>> PriceExtrasAsync(
        MySqlConnection connection, string tenantId, IReadOnlyList<ExtraSelection> selections, int days, Func<string, object, CommandDefinition> command)
    {
        if (selections.Count == 0)
        {
            return [];
        }

        var ids = selections.Select(s => s.ExtraId).ToArray();
        var prices = (await connection.QueryAsync<ExtraPriceRow>(command(
            "SELECT id, price_per_day FROM extras WHERE tenant_id = @tenantId AND is_active = true AND id IN @ids", new { tenantId, ids })))
            .ToDictionary(row => row.Id, row => row.PricePerDay, StringComparer.Ordinal);

        if (prices.Count != selections.Count)
        {
            throw new ReservationException(ReservationFailure.Invalid, "One or more selected extras are unavailable");
        }

        return [.. selections.Select(s => (s.ExtraId, s.Quantity, ReservationPricing.ExtraPrice(prices[s.ExtraId], days, s.Quantity)))];
    }

    public async Task<IReadOnlyList<ReservationListItem>> ListForCustomerAsync(string tenantId, string customerAccountId, CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT {Columns},
              (SELECT url FROM car_images WHERE tenant_id = c.tenant_id AND car_id = c.id ORDER BY is_primary DESC, sort_order ASC LIMIT 1) AS car_image,
              {WithCar}
            WHERE r.tenant_id = @tenantId AND r.customer_account_id = @customerAccountId
            ORDER BY r.created_at DESC, r.id
            """;

        await using var connection = await connections.OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<ReservationListItem>(new CommandDefinition(sql, new { tenantId, customerAccountId }, cancellationToken: cancellationToken));
        return rows.AsList();
    }

    public async Task<ReservationDetail?> GetForCustomerAsync(string tenantId, string id, string customerAccountId, CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT {Columns}, {WithCar}
            WHERE r.tenant_id = @tenantId AND r.id = @id AND r.customer_account_id = @customerAccountId;

            SELECT re.id, re.reservation_id, re.extra_id, re.quantity, re.price, e.name, e.icon
            FROM reservation_extras re
            JOIN extras e ON e.tenant_id = re.tenant_id AND e.id = re.extra_id
            WHERE re.tenant_id = @tenantId AND re.reservation_id = @id
            ORDER BY e.name, re.id;
            """;

        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var results = await connection.QueryMultipleAsync(new CommandDefinition(
            sql, new { tenantId, id, customerAccountId }, cancellationToken: cancellationToken));

        var reservation = await results.ReadSingleOrDefaultAsync<ReservationDetail>();
        if (reservation is null)
        {
            return null;
        }

        var extras = (await results.ReadAsync<ReservationExtraLine>()).AsList();
        return reservation with { Extras = extras };
    }

    public async Task<Reservation?> CancelAsync(string tenantId, string id, string customerAccountId, CancellationToken cancellationToken)
    {
        // Same two steps as Express: a reservation that is already cancelled is returned again.
        await using var connection = await connections.OpenAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            """
            UPDATE reservations SET status = 'cancelled'
            WHERE tenant_id = @tenantId AND id = @id AND customer_account_id = @customerAccountId AND status IN ('pending', 'confirmed')
            """,
            new { tenantId, id, customerAccountId }, cancellationToken: cancellationToken));

        var reservation = await connection.QuerySingleOrDefaultAsync<Reservation>(new CommandDefinition(
            $"SELECT {Columns} FROM reservations r WHERE r.tenant_id = @tenantId AND r.id = @id AND r.customer_account_id = @customerAccountId",
            new { tenantId, id, customerAccountId }, cancellationToken: cancellationToken));
        return reservation is { Status: "cancelled" } ? reservation : null;
    }

    private sealed class CarRow
    {
        public decimal PricePerDay { get; init; }
        public bool IsAvailable { get; init; }
    }

    private sealed class ExtraPriceRow
    {
        public required string Id { get; init; }
        public decimal PricePerDay { get; init; }
    }
}
