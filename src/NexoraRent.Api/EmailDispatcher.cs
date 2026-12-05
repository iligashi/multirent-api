using NexoraRent.Core.Email;

namespace NexoraRent.Api;

/// <summary>
/// Every 30 seconds, sends the queued emails of the outbox (ADR 22). Each email is sent under a
/// row lock that other instances skip, and a failure is tried again later (see <see cref="EmailRetry"/>).
/// Logs ids and outcomes only: never an address, a subject or a body. Off while email is off.
/// </summary>
internal sealed partial class EmailDispatcher(
    IServiceScopeFactory scopes, EmailSettings settings, TimeProvider time, ILogger<EmailDispatcher> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);
    private const int BatchSize = 20;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!settings.On)
        {
            return;
        }

        try
        {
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
        if (settings.Transport is not { } transport)
        {
            return;
        }

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var outbox = scope.ServiceProvider.GetRequiredService<IEmailOutbox>();
            var now = time.GetUtcNow().UtcDateTime;
            foreach (var id in await outbox.DueAsync(now, BatchSize, cancellationToken))
            {
                var outcome = await outbox.DeliverAsync(id, transport, now, cancellationToken);
                if (outcome != EmailDelivery.None)
                {
                    LogDelivery(logger, id, outcome);
                }
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogFailed(logger, exception);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Email {EmailId}: {Outcome}")]
    private static partial void LogDelivery(ILogger logger, string emailId, EmailDelivery outcome);

    [LoggerMessage(Level = LogLevel.Error, Message = "Email sender failed; it runs again in 30 seconds")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
