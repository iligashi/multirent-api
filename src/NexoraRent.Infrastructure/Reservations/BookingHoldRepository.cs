using Dapper;
using NexoraRent.Core.Reservations;
using NexoraRent.Infrastructure.Data;

namespace NexoraRent.Infrastructure.Reservations;

/// <summary>
/// Expires unanswered pending bookings and forgets old idempotency keys (ADR 13). Both statements
/// are safe to run from several API instances at once. A booking staff confirm at the same moment
/// keeps its new status: the update re-reads a locked row, which then no longer matches.
/// </summary>
public sealed class BookingHoldRepository(MySqlConnectionFactory connections) : IBookingHoldRepository
{
    public async Task<HoldSweep> SweepAsync(CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        var expired = await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE reservations SET status = 'expired' WHERE status = 'pending' AND hold_expires_at <= UTC_TIMESTAMP()",
            cancellationToken: cancellationToken));
        var forgotten = await connection.ExecuteAsync(new CommandDefinition(
            $"DELETE FROM reservation_requests WHERE created_at < UTC_TIMESTAMP() - INTERVAL {IdempotencyKeys.KeptHours} HOUR",
            cancellationToken: cancellationToken));
        return new HoldSweep(expired, forgotten);
    }
}
