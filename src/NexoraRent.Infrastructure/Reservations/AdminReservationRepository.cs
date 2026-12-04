using System.Globalization;
using Dapper;
using MySqlConnector;
using NexoraRent.Core;
using NexoraRent.Core.Documents;
using NexoraRent.Core.Drivers;
using NexoraRent.Core.Loyalty;
using NexoraRent.Core.Reservations;
using NexoraRent.Infrastructure.Data;
using NexoraRent.Infrastructure.Drivers;

namespace NexoraRent.Infrastructure.Reservations;

/// <summary>
/// The reservation routes of <c>admin.routes.js</c> and <c>updateReservationStatus</c> /
/// <c>extendReservation</c> in <c>services/reservations.js</c>. Writes take the same per-car lock
/// as every booking, so they never interleave with a booking of the same car on either API.
/// </summary>
public sealed class AdminReservationRepository(MySqlConnectionFactory connections) : IAdminReservationRepository
{
    private const string Columns = ReservationSql.Columns;

    private const string Customer = """
        COALESCE(r.guest_name, CONCAT(u.first_name, ' ', u.last_name)) AS customer_name,
        COALESCE(r.guest_phone, u.phone) AS customer_phone,
        COALESCE(r.guest_email, u.email) AS customer_email
        """;

    private const string WithCarAndCustomer = """
        FROM reservations r
        JOIN cars c ON c.tenant_id = r.tenant_id AND c.id = r.car_id
        LEFT JOIN customer_accounts u ON u.tenant_id = r.tenant_id AND u.id = r.customer_account_id
        """;

    private const string DateTimeFormat = "yyyy-MM-dd HH:mm:ss";

    /// <summary>A booking within a scoped member's branches (ADR 18); bind <c>@branchIds</c> as an array.</summary>
    private const string InScope = "(r.pickup_location IN @branchIds OR r.dropoff_location IN @branchIds)";

    public async Task<AdminReservationPage> ListAsync(string tenantId, AdminReservationFilter filter, Paging paging, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(paging);

        var conditions = new List<string> { "r.tenant_id = @tenantId" };
        if (filter.Status is not null)
        {
            conditions.Add("r.status = @status");
        }

        if (filter.CarId is not null)
        {
            conditions.Add("r.car_id = @carId");
        }

        if (filter.Search is not null)
        {
            conditions.Add("(r.reservation_no LIKE @search OR r.guest_name LIKE @search OR CONCAT(u.first_name, ' ', u.last_name) LIKE @search)");
        }

        if (filter.BranchIds is not null)
        {
            conditions.Add(InScope);
        }

        var where = $"WHERE {string.Join(" AND ", conditions)}";
        var sql = $"""
            SELECT {Columns}, c.brand, c.model, {Customer}
            {WithCarAndCustomer}
            {where}
            ORDER BY r.created_at DESC, r.id
            LIMIT @limit OFFSET @offset;

            SELECT COUNT(*) FROM reservations r LEFT JOIN customer_accounts u ON u.tenant_id = r.tenant_id AND u.id = r.customer_account_id {where};
            """;

        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var results = await connection.QueryMultipleAsync(new CommandDefinition(sql, new
        {
            tenantId,
            status = filter.Status,
            carId = filter.CarId,
            search = filter.Search is null ? null : SqlLike.Contains(filter.Search),
            branchIds = Scope(filter.BranchIds),
            limit = paging.Limit,
            offset = paging.Offset,
        }, cancellationToken: cancellationToken));

        var reservations = (await results.ReadAsync<AdminReservation>()).AsList();
        return new AdminReservationPage(reservations, await results.ReadSingleAsync<int>());
    }

    public async Task<IReadOnlyList<CarCalendar>> CalendarAsync(string tenantId, IReadOnlyList<string>? branchIds, CancellationToken cancellationToken)
    {
        const string open = "r.status NOT IN ('cancelled', 'rejected', 'expired')";
        var carScope = branchIds is null
            ? string.Empty
            : $" AND (c.home_branch_id IN @branchIds OR EXISTS (SELECT 1 FROM reservations r WHERE r.tenant_id = c.tenant_id AND r.car_id = c.id AND {open} AND {InScope}))";
        var bookingScope = branchIds is null ? string.Empty : $" AND {InScope}";

        // Two queries in place of Express's one query per car.
        var sql = $"""
            SELECT c.id AS car_id, CONCAT(c.brand, ' ', c.model) AS car_name FROM cars c WHERE c.tenant_id = @tenantId{carScope} ORDER BY c.brand, c.model, c.id;

            SELECT r.car_id, r.id, r.pickup_date AS start, r.dropoff_date AS `end`, r.status,
              COALESCE(r.guest_name, CONCAT(u.first_name, ' ', u.last_name)) AS customer
            FROM reservations r
            LEFT JOIN customer_accounts u ON u.tenant_id = r.tenant_id AND u.id = r.customer_account_id
            WHERE r.tenant_id = @tenantId AND {open}{bookingScope}
            ORDER BY r.pickup_date, r.id;
            """;

        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var results = await connection.QueryMultipleAsync(new CommandDefinition(
            sql, new { tenantId, branchIds = Scope(branchIds) }, cancellationToken: cancellationToken));
        var cars = (await results.ReadAsync<(string CarId, string CarName)>()).AsList();
        var bookings = (await results.ReadAsync<CalendarRow>()).ToLookup(row => row.CarId, StringComparer.Ordinal);

        return [.. cars.Select(car => new CarCalendar(car.CarId, car.CarName, [.. bookings[car.CarId].Select(row => new CalendarBooking
        {
            Id = row.Id,
            Start = row.Start,
            End = row.End,
            Status = row.Status,
            Customer = row.Customer,
        })]))];
    }

    public async Task<StatusChange> UpdateStatusAsync(string tenantId, string id, string status, string? adminNotes, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        var carId = await CarOfAsync(connection, tenantId, id, cancellationToken);

        return await CarReservationLock.RunAsync(connection, carId, async () =>
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            var occupying = AdminReservationRequest.OccupyingStatuses.Contains(status, StringComparer.Ordinal);

            var carAvailable = await connection.QuerySingleOrDefaultAsync<bool?>(Command(
                "SELECT is_available FROM cars WHERE tenant_id = @tenantId AND id = @carId FOR UPDATE", new { tenantId, carId }));
            if (carAvailable is null)
            {
                throw new ReservationException(ReservationFailure.NotFound, "Car not found");
            }

            if (occupying && carAvailable == false)
            {
                throw new ReservationException(ReservationFailure.Conflict, "Car is not available");
            }

            var current = await connection.QuerySingleOrDefaultAsync<StatusRow>(Command(
                "SELECT status, pickup_date, dropoff_date, customer_account_id AS user_id, total_price, loyalty_points_earned FROM reservations WHERE tenant_id = @tenantId AND id = @id FOR UPDATE",
                new { tenantId, id }))
                ?? throw new ReservationException(ReservationFailure.NotFound, "Reservation not found");

            var turnaround = await CarOccupancy.TurnaroundAsync(connection, transaction, tenantId, cancellationToken);
            if (occupying && await CarOccupancy.FindClashAsync(
                    connection, transaction, tenantId, carId, id, current.PickupDate, current.DropoffDate, turnaround, cancellationToken) is not null)
            {
                throw new ReservationException(ReservationFailure.Conflict, "Car is not available for selected dates");
            }

            // Keys are handed over only to checked drivers (ADR 12), against the rental's current dates.
            if (status == "active" && current.Status != "active")
            {
                var drivers = await RentalDriverRepository.LoadAsync(connection, transaction, tenantId, id, cancellationToken);
                var problems = DriverChecks.PickupProblems(
                    drivers, DriverChecks.Day(current.PickupDate), DriverChecks.Day(current.DropoffDate), DriverCheckRules.Default);
                if (problems.Count > 0)
                {
                    throw new ReservationException(ReservationFailure.Conflict, DriverChecks.PickupRefusal(problems));
                }
            }

            // A booking set (back) to pending gets a new 24-hour hold; any other status needs none (ADR 13).
            // hold_expires_at is assigned first: MySQL applies SET left to right, so it still sees the old status.
            await connection.ExecuteAsync(Command(
                """
                UPDATE reservations
                SET hold_expires_at = CASE
                      WHEN @status <> 'pending' THEN NULL
                      WHEN status = 'pending' THEN hold_expires_at
                      ELSE UTC_TIMESTAMP() + INTERVAL @holdHours HOUR END,
                    status = @status, admin_notes = COALESCE(@adminNotes, admin_notes)
                WHERE tenant_id = @tenantId AND id = @id
                """,
                new { status, adminNotes, tenantId, id, holdHours = BookingHolds.PendingHoldHours }));

            // Express earns again every time a booking is marked completed; here only the first time.
            if (status == "completed" && current.Status != "completed" && current.UserId is not null && (current.LoyaltyPointsEarned ?? 0) == 0)
            {
                await EarnPointsAsync(connection, tenantId, current.UserId, id, current.TotalPrice, Command);
            }

            var reservation = await connection.QuerySingleAsync<ReservationWithCustomer>(Command($"""
                SELECT {Columns}, COALESCE(r.guest_phone, u.phone) AS customer_phone,
                  COALESCE(r.guest_name, CONCAT(u.first_name, ' ', u.last_name)) AS customer_name
                FROM reservations r LEFT JOIN customer_accounts u ON u.tenant_id = r.tenant_id AND u.id = r.customer_account_id WHERE r.tenant_id = @tenantId AND r.id = @id
                """, new { tenantId, id }));

            await transaction.CommitAsync(cancellationToken);
            return new StatusChange(current.Status, status, reservation);

            CommandDefinition Command(string sql, object parameters) => new(sql, parameters, transaction, cancellationToken: cancellationToken);
        }, cancellationToken);
    }

    /// <summary><c>earnLoyaltyPoints</c>: one point per whole euro, logged as an <c>earn</c> transaction.</summary>
    private static async Task EarnPointsAsync(
        MySqlConnection connection, string tenantId, string customerAccountId, string reservationId, decimal totalPrice, Func<string, object, CommandDefinition> command)
    {
        var points = (int)Math.Min(int.MaxValue, Math.Floor(totalPrice));
        if (points <= 0)
        {
            return;
        }

        // The account is made on first use; the unique (tenant_id, customer_account_id) keeps a racing request from making two.
        await connection.ExecuteAsync(command(
            "INSERT IGNORE INTO loyalty_accounts (id, tenant_id, customer_account_id) VALUES (@id, @tenantId, @customerAccountId)",
            new { id = Guid.NewGuid().ToString(), tenantId, customerAccountId }));
        var account = await connection.QuerySingleAsync<(string Id, int? Balance, int? Lifetime)>(command(
            "SELECT id, points_balance, lifetime_points FROM loyalty_accounts WHERE tenant_id = @tenantId AND customer_account_id = @customerAccountId FOR UPDATE",
            new { tenantId, customerAccountId }));

        if (LoyaltyPoints.Apply(account.Balance, account.Lifetime, points) is not { } totals)
        {
            // The totals would not fit their INT columns; Express fails here after the status changed.
            return;
        }

        await connection.ExecuteAsync(command(
            "UPDATE loyalty_accounts SET points_balance = @Balance, lifetime_points = @Lifetime, tier = @Tier WHERE tenant_id = @tenantId AND id = @id",
            new { totals.Balance, totals.Lifetime, totals.Tier, tenantId, id = account.Id }));
        await connection.ExecuteAsync(command(
            """
            INSERT INTO loyalty_transactions (id, tenant_id, account_id, reservation_id, type, points, description)
            VALUES (@transactionId, @tenantId, @accountId, @reservationId, 'earn', @points, 'Earned from reservation')
            """,
            new { transactionId = Guid.NewGuid().ToString(), tenantId, accountId = account.Id, reservationId, points }));
        await connection.ExecuteAsync(command(
            "UPDATE reservations SET loyalty_points_earned = @points WHERE tenant_id = @tenantId AND id = @reservationId", new { points, tenantId, reservationId }));
    }

    public async Task<(AdminReservation Reservation, IReadOnlyDictionary<string, object> Changes)> ExtendAsync(
        string tenantId, string id, int extraDays, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        var carId = await CarOfAsync(connection, tenantId, id, cancellationToken);

        return await CarReservationLock.RunAsync(connection, carId, async () =>
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await connection.ExecuteAsync(Command("SELECT id FROM cars WHERE tenant_id = @tenantId AND id = @carId FOR UPDATE", new { tenantId, carId }));

            var reservation = await connection.QuerySingleOrDefaultAsync<Reservation>(Command(
                $"SELECT {Columns} FROM reservations r WHERE r.tenant_id = @tenantId AND r.id = @id FOR UPDATE", new { tenantId, id }))
                ?? throw new ReservationException(ReservationFailure.NotFound, "Reservation not found");
            if (AdminReservationRequest.ClosedStatuses.Contains(reservation.Status, StringComparer.Ordinal))
            {
                throw new ReservationException(ReservationFailure.Invalid, $"Cannot extend a {reservation.Status} reservation");
            }

            var newDropoff = reservation.DropoffDate.AddDays(extraDays);
            var turnaround = await CarOccupancy.TurnaroundAsync(connection, transaction, tenantId, cancellationToken);
            if (await CarOccupancy.FindClashAsync(
                    connection, transaction, tenantId, carId, id, reservation.PickupDate, newDropoff, turnaround, cancellationToken) is not null)
            {
                throw new ReservationException(ReservationFailure.Conflict, "Car is not available for the extended dates");
            }

            var lines = (await connection.QueryAsync<(string Id, decimal Price)>(Command(
                "SELECT id, price FROM reservation_extras WHERE tenant_id = @tenantId AND reservation_id = @id ORDER BY id FOR UPDATE", new { tenantId, id }))).AsList();
            var extension = ReservationExtensions.Extend(new ExtensionInput(
                reservation.PickupDate,
                reservation.DropoffDate,
                reservation.TotalDays,
                reservation.DailyRate,
                reservation.Discount,
                reservation.ExtrasTotal,
                [.. lines.Select(line => line.Price)]), extraDays);

            for (var i = 0; i < lines.Count; i++)
            {
                await connection.ExecuteAsync(Command(
                    "UPDATE reservation_extras SET price = @price WHERE tenant_id = @tenantId AND id = @lineId", new { price = extension.NewExtraLinePrices[i], tenantId, lineId = lines[i].Id }));
            }

            await connection.ExecuteAsync(Command(
                """
                UPDATE reservations SET dropoff_date = @dropoff, total_days = @days, extras_total = @extrasTotal, total_price = @totalPrice
                WHERE tenant_id = @tenantId AND id = @id
                """,
                new { tenantId, dropoff = extension.NewDropoff, days = extension.NewTotalDays, extrasTotal = extension.NewExtrasTotal, totalPrice = extension.NewTotalPrice, id }));

            var updated = await connection.QuerySingleAsync<AdminReservation>(Command(
                $"SELECT {Columns}, c.brand, c.model, {Customer} {WithCarAndCustomer} WHERE r.tenant_id = @tenantId AND r.id = @id", new { tenantId, id }));
            await transaction.CommitAsync(cancellationToken);

            // The audit summary of extendReservation: dates as MySQL text, money as fixed-point text.
            var changes = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["dropoff_date"] = new { from = Text(reservation.DropoffDate), to = Text(extension.NewDropoff) },
                ["total_days"] = new { from = reservation.TotalDays, to = extension.NewTotalDays },
                ["extras_total"] = new { from = Money(reservation.ExtrasTotal ?? 0), to = Money(extension.NewExtrasTotal) },
                ["total_price"] = new { from = Money(reservation.TotalPrice), to = Money(extension.NewTotalPrice) },
            };
            return ((AdminReservation, IReadOnlyDictionary<string, object>))(updated, changes);

            CommandDefinition Command(string sql, object parameters) => new(sql, parameters, transaction, cancellationToken: cancellationToken);
        }, cancellationToken);
    }

    public async Task<AdminCreatedReservation> GetCreatedAsync(string tenantId, string id, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        return await connection.QuerySingleAsync<AdminCreatedReservation>(new CommandDefinition(
            $"""
            SELECT {Columns}, c.brand, c.model,
              pl.name AS pickup_location_name, dl.name AS dropoff_location_name
            FROM reservations r
            JOIN cars c ON c.tenant_id = r.tenant_id AND c.id = r.car_id
            LEFT JOIN branches pl ON pl.tenant_id = r.tenant_id AND pl.id = r.pickup_location
            LEFT JOIN branches dl ON dl.tenant_id = r.tenant_id AND dl.id = r.dropoff_location
            WHERE r.tenant_id = @tenantId AND r.id = @id
            """,
            new { tenantId, id }, cancellationToken: cancellationToken));
    }

    public async Task<InvoiceData?> GetInvoiceAsync(string tenantId, string id, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT r.reservation_no, r.created_at, r.status, r.pickup_date, r.dropoff_date, r.total_days,
              r.daily_rate, r.extras_total, r.discount, r.total_price,
              c.brand, c.model, c.year, c.color, c.license_plate, c.category,
              pl.name AS pickup_location_name, pl.address AS pickup_address,
              dl.name AS dropoff_location_name, dl.address AS dropoff_address,
              COALESCE(r.guest_name, CONCAT(u.first_name, ' ', u.last_name)) AS customer_name,
              COALESCE(r.guest_email, u.email) AS customer_email,
              COALESCE(r.guest_phone, u.phone) AS customer_phone
            FROM reservations r
            JOIN cars c ON c.tenant_id = r.tenant_id AND c.id = r.car_id
            LEFT JOIN branches pl ON pl.tenant_id = r.tenant_id AND pl.id = r.pickup_location
            LEFT JOIN branches dl ON dl.tenant_id = r.tenant_id AND dl.id = r.dropoff_location
            LEFT JOIN customer_accounts u ON u.tenant_id = r.tenant_id AND u.id = r.customer_account_id
            WHERE r.tenant_id = @tenantId AND r.id = @id;

            SELECT e.name, re.quantity, re.price
            FROM reservation_extras re
            JOIN extras e ON e.tenant_id = re.tenant_id AND e.id = re.extra_id
            WHERE re.tenant_id = @tenantId AND re.reservation_id = @id
            ORDER BY e.name, re.id;

            SELECT `key`, value FROM settings WHERE tenant_id = @tenantId AND `key` IN ('company_name', 'company_address', 'company_phone', 'company_email');
            """;

        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var results = await connection.QueryMultipleAsync(new CommandDefinition(sql, new { tenantId, id }, cancellationToken: cancellationToken));
        var invoice = await results.ReadSingleOrDefaultAsync<InvoiceData>();
        if (invoice is null)
        {
            return null;
        }

        var extras = (await results.ReadAsync<InvoiceExtra>()).AsList();
        var settings = (await results.ReadAsync<(string Key, string Value)>()).ToDictionary(row => row.Key, row => row.Value, StringComparer.Ordinal);
        return invoice with { Extras = extras, Settings = settings };
    }

    private static async Task<string> CarOfAsync(MySqlConnection connection, string tenantId, string id, CancellationToken cancellationToken) =>
        await connection.QuerySingleOrDefaultAsync<string>(new CommandDefinition(
            "SELECT car_id FROM reservations WHERE tenant_id = @tenantId AND id = @id", new { tenantId, id }, cancellationToken: cancellationToken))
        ?? throw new ReservationException(ReservationFailure.NotFound, "Reservation not found");

    /// <summary>The scope as an array, which Dapper expands for <c>IN</c> (a list would go through the JSON handler); never empty.</summary>
    private static string[]? Scope(IReadOnlyList<string>? branchIds) =>
        branchIds is null ? null : branchIds.Count == 0 ? [string.Empty] : [.. branchIds];

    private static string Text(DateTime value) => value.ToString(DateTimeFormat, CultureInfo.InvariantCulture);

    private static string Money(decimal value) => value.ToString("0.00", CultureInfo.InvariantCulture);

    private sealed class StatusRow
    {
        public required string Status { get; init; }
        public DateTime PickupDate { get; init; }
        public DateTime DropoffDate { get; init; }
        public string? UserId { get; init; }
        public decimal TotalPrice { get; init; }
        public int? LoyaltyPointsEarned { get; init; }
    }

    private sealed class CalendarRow
    {
        public required string CarId { get; init; }
        public required string Id { get; init; }
        public DateTime Start { get; init; }
        public DateTime End { get; init; }
        public required string Status { get; init; }
        public string? Customer { get; init; }
    }
}
