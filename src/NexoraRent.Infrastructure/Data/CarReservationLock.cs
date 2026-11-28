using Dapper;
using MySqlConnector;
using NexoraRent.Core.Reservations;

namespace NexoraRent.Infrastructure.Data;

/// <summary>
/// The per-car advisory lock that Express also takes (<c>nexorarent:reservation:{carId}</c>), so
/// bookings, status changes and extensions of one car never interleave across the two APIs.
/// </summary>
internal static class CarReservationLock
{
    private const int TimeoutSeconds = 30;

    /// <summary>Runs <paramref name="work"/> while holding the car's lock on <paramref name="connection"/>.</summary>
    /// <exception cref="ReservationException">The lock was not free within 30 seconds (503 in Express).</exception>
    public static async Task<T> RunAsync<T>(MySqlConnection connection, string carId, Func<Task<T>> work, CancellationToken cancellationToken)
    {
        var lockName = $"nexorarent:reservation:{carId}";
        var acquired = await connection.ExecuteScalarAsync<long?>(new CommandDefinition(
            "SELECT GET_LOCK(@lockName, @timeout)", new { lockName, timeout = TimeoutSeconds }, cancellationToken: cancellationToken));
        if (acquired != 1)
        {
            throw new ReservationException(ReservationFailure.Busy, "Reservation system is busy; try again shortly");
        }

        try
        {
            return await work();
        }
        finally
        {
            // Release even when the request was cancelled, or the car stays locked for this connection's lifetime.
            await connection.ExecuteScalarAsync<long?>(new CommandDefinition(
                "SELECT RELEASE_LOCK(@lockName)", new { lockName }, cancellationToken: CancellationToken.None));
        }
    }
}
