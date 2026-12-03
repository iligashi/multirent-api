using NexoraRent.Api.Endpoints;
using NexoraRent.Core.Drivers;

namespace NexoraRent.Api;

/// <summary>
/// Removes the personal fields of drivers a year after their rental closed (ADR 12), and their
/// document scans after 90 days (ADR 15), once soon after start-up and then daily. Clearing is idempotent, so several API instances running it at
/// once do no harm; a failed run is logged and tried again at the next one.
/// </summary>
internal sealed partial class DriverDocumentRetention(
    IServiceScopeFactory scopes, TimeProvider time, ILogger<DriverDocumentRetention> logger) : BackgroundService
{
    /// <summary>How long document fields stay with a closed rental.</summary>
    public static readonly TimeSpan KeepFor = TimeSpan.FromDays(365);

    /// <summary>Scans removed per run at most; the rest follow the next day.</summary>
    internal const int ScanBatch = 500;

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
            var now = time.GetUtcNow().UtcDateTime;

            // Scans first: they go after 90 days, so none should be left when the fields go.
            var scans = scope.ServiceProvider.GetRequiredService<IDocumentScanRepository>();
            var expired = await scans.ListExpiredAsync(now - DocumentScanRules.KeepFor, ScanBatch, cancellationToken);
            var removed = await DocumentScanRemoval.RemoveAsync(
                expired, scans, scope.ServiceProvider.GetRequiredService<IDocumentStorage>(), cancellationToken);
            if (removed > 0)
            {
                LogScansRemoved(logger, removed);
            }

            var purged = await drivers.PurgeExpiredAsync(now - KeepFor, cancellationToken);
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

    [LoggerMessage(Level = LogLevel.Information, Message = "Driver document retention: removed {Count} document scans")]
    private static partial void LogScansRemoved(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "Driver document retention failed; it runs again tomorrow")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
