using NexoraRent.Core.Reservations;

namespace NexoraRent.Api;

/// <summary>
/// Every five minutes, marks pending bookings whose 24-hour hold ran out as <c>expired</c> and
/// forgets old idempotency keys (ADR 13). Availability does not wait for it: a lapsed hold stops
/// holding the car at once; this only makes the status say so. A failed run is logged and tried again.
/// </summary>
internal sealed partial class BookingHoldExpiry(
    IServiceScopeFactory scopes, TimeProvider time, ILogger<BookingHoldExpiry> logger) : BackgroundService
{
    private static readonly TimeSpan FirstRun = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(FirstRun, time, stoppingToken);
            using var timer = new PeriodicTimer(Interval, time);
            do
            {
                await RunOnceAsync(stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down.
        }
    }

    internal async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var holds = scope.ServiceProvider.GetRequiredService<IBookingHoldRepository>();
            var sweep = await holds.SweepAsync(cancellationToken);
            if (sweep.Expired > 0)
            {
                LogExpired(logger, sweep.Expired);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogFailed(logger, exception);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Booking holds: {Count} unanswered pending bookings expired")]
    private static partial void LogExpired(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "Booking hold expiry failed; it runs again in five minutes")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
