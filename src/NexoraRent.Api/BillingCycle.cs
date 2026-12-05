using NexoraRent.Core.Billing;

namespace NexoraRent.Api;

/// <summary>
/// Every 15 minutes, moves on the subscriptions whose trial or period has ended (ADR 21): charges
/// the saved card, marks a company without one past due, or ends a cancelled subscription. Each
/// company is handled in its own transaction with its subscription row locked, so instances
/// running side by side cannot charge a month twice. Owners are emailed about a failed renewal or a
/// trial ended without a card when email is set up (ADR 22). Off while billing is off.
/// </summary>
internal sealed partial class BillingCycle(
    IServiceScopeFactory scopes, BillingSettings settings, EmailSettings email, TimeProvider time, ILogger<BillingCycle> logger) : BackgroundService
{
    private static readonly TimeSpan FirstRun = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);
    private const int BatchSize = 100;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!settings.On)
        {
            return;
        }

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
        if (settings.Provider is not { } provider)
        {
            return;
        }

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var billing = scope.ServiceProvider.GetRequiredService<IBillingRepository>();
            var now = time.GetUtcNow().UtcDateTime;
            foreach (var tenantId in await billing.DueAsync(now, BatchSize, cancellationToken))
            {
                try
                {
                    var step = await billing.RunCycleAsync(tenantId, provider, now, email.BillingMail, cancellationToken);
                    LogStep(logger, tenantId, step);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    // One company's failure does not hold up the others; it is due again next run.
                    LogCompanyFailed(logger, tenantId, exception);
                }
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogFailed(logger, exception);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Billing: company {TenantId}: {Step}")]
    private static partial void LogStep(ILogger logger, string tenantId, CycleStep step);

    [LoggerMessage(Level = LogLevel.Error, Message = "Billing: company {TenantId} could not be moved on; it is tried again next run")]
    private static partial void LogCompanyFailed(ILogger logger, string tenantId, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Billing cycle failed; it runs again in 15 minutes")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
