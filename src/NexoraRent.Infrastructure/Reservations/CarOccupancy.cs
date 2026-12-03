using Dapper;
using MySqlConnector;
using NexoraRent.Core.Reservations;

namespace NexoraRent.Infrastructure.Reservations;

/// <summary>
/// The one rule for whether a booking holds a car's time (ADR 13). Every booking write and every
/// availability read uses it; a write calls it under the car lock (<c>CarReservationLock</c>).
/// </summary>
/// <remarks>
/// The reads take no row locks. The car lock is what serializes writers, and every write
/// transaction begins after it is held, so its first read already sees every committed booking.
/// A <c>FOR UPDATE</c> range here would also lock the index gap after the car's last booking,
/// which belongs to the next car, and let bookings of two different cars deadlock.
/// </remarks>
internal static class CarOccupancy
{
    /// <summary>
    /// A reservation that holds its car: confirmed, active, or pending with a hold that has not run
    /// out. A pending booking without a hold time (made before ADR 13 by hand) still holds.
    /// </summary>
    public const string Holds = """
        (status IN ('confirmed', 'active')
          OR (status = 'pending' AND (hold_expires_at IS NULL OR hold_expires_at > UTC_TIMESTAMP())))
        """;

    /// <summary>
    /// Reservations of <c>@carId</c> other than <c>@exceptId</c> that hold time inside
    /// <c>[@windowFrom, @windowTo)</c>, a booking widened by the turnaround.
    /// </summary>
    private const string ClashSql = $"""
        SELECT id FROM reservations
        WHERE tenant_id = @tenantId AND car_id = @carId AND id <> @exceptId AND {Holds}
          AND pickup_date < @windowTo AND dropoff_date > @windowFrom
        LIMIT 1
        """;

    /// <summary>The company's turnaround in minutes (0 when not set).</summary>
    public static async Task<int> TurnaroundAsync(
        MySqlConnection connection, MySqlTransaction? transaction, string tenantId, CancellationToken cancellationToken) =>
        Turnaround.FromSetting(await connection.QuerySingleOrDefaultAsync<string?>(new CommandDefinition(
            "SELECT value FROM settings WHERE tenant_id = @tenantId AND `key` = @key",
            new { tenantId, key = Turnaround.SettingKey }, transaction, cancellationToken: cancellationToken)));

    /// <summary>
    /// The id of a booking that clashes with <paramref name="pickup"/>–<paramref name="dropoff"/>
    /// on the car, or null. Under the car lock the answer holds until the writer commits.
    /// </summary>
    public static async Task<string?> FindClashAsync(
        MySqlConnection connection,
        MySqlTransaction? transaction,
        string tenantId,
        string carId,
        string? exceptId,
        DateTime pickup,
        DateTime dropoff,
        int turnaroundMinutes,
        CancellationToken cancellationToken)
    {
        var (from, to) = Turnaround.Window(pickup, dropoff, turnaroundMinutes);
        return await connection.QueryFirstOrDefaultAsync<string?>(new CommandDefinition(
            ClashSql,
            new { tenantId, carId, exceptId = exceptId ?? string.Empty, windowFrom = from, windowTo = to },
            transaction,
            cancellationToken: cancellationToken));
    }

    /// <summary>The times a car is held, widened by the turnaround, so a date picker offers only bookable times.</summary>
    public static async Task<IReadOnlyList<BlockedPeriod>> BlockedPeriodsAsync(
        MySqlConnection connection, string tenantId, string carId, CancellationToken cancellationToken)
    {
        var turnaround = await TurnaroundAsync(connection, null, tenantId, cancellationToken);
        var rows = await connection.QueryAsync<BlockedPeriod>(new CommandDefinition(
            $"SELECT pickup_date, dropoff_date FROM reservations WHERE tenant_id = @tenantId AND car_id = @carId AND {Holds} ORDER BY pickup_date",
            new { tenantId, carId },
            cancellationToken: cancellationToken));
        return [.. rows.Select(row =>
        {
            var (from, to) = Turnaround.Window(row.PickupDate, row.DropoffDate, turnaround);
            return new BlockedPeriod(from, to);
        })];
    }
}
