using NexoraRent.Core.Drivers;

namespace NexoraRent.Api;

/// <summary>
/// Removes the personal fields of drivers a year after their rental closed (ADR 12), once soon
/// after start-up and then daily. Clearing is idempotent, so several API instances running it at
/// once do no harm; a failed run is logged and tried again at the next one.
/// </summary>
internal sealed partial class DriverDocumentRetention(
    IServiceScopeFactory scopes, TimeProvider time, ILogger<DriverDocumentRetention> logger) : BackgroundService
{
    /// <summary>How long document fields stay with a closed rental.</summary>
    public static readonly TimeSpan KeepFor = TimeSpan.FromDays(365);

    private static readonly TimeSpan FirstRun = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Interval = TimeSpan.FromDays(1);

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
            var drivers = scope.ServiceProvider.GetRequiredService<IRentalDriverRepository>();
            var purged = await drivers.PurgeExpiredAsync(time.GetUtcNow().UtcDateTime - KeepFor, cancellationToken);
            if (purged > 0)
            {
                LogPurged(logger, purged);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogFailed(logger, exception);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Driver document retention: removed the documents of {Count} drivers")]
    private static partial void LogPurged(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "Driver document retention failed; it runs again tomorrow")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
