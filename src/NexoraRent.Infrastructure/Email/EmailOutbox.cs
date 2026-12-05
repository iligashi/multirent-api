using Dapper;
using MySqlConnector;
using NexoraRent.Core.Email;
using NexoraRent.Infrastructure.Data;

namespace NexoraRent.Infrastructure.Email;

/// <summary>
/// The <c>email_outbox</c> table (ADR 22). <see cref="EnqueueAsync"/> joins the caller's
/// transaction; <see cref="DeliverAsync"/> sends one email under a row lock that other instances
/// skip (<c>SKIP LOCKED</c>), so two senders never send it twice.
/// </summary>
public sealed class EmailOutbox(MySqlConnectionFactory connections) : IEmailOutbox
{
    /// <summary>
    /// Queues an email in the caller's transaction. A second email with the same
    /// <paramref name="dedupeKey"/> is ignored, so a retried change does not email twice.
    /// </summary>
    public static Task EnqueueAsync(
        MySqlConnection connection, MySqlTransaction transaction, string? tenantId, string kind, string dedupeKey, OutgoingEmail email,
        DateTime now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(email);
        return connection.ExecuteAsync(new CommandDefinition("""
            INSERT IGNORE INTO email_outbox (id, tenant_id, kind, dedupe_key, to_email, subject, body_text, next_attempt_at)
            VALUES (@id, @tenantId, @kind, @dedupeKey, @To, @Subject, @Body, @now)
            """,
            new { id = Guid.NewGuid().ToString(), tenantId, kind, dedupeKey, email.To, email.Subject, email.Body, now = WholeSeconds(now) },
            transaction, cancellationToken: cancellationToken));
    }

    /// <summary>
    /// <paramref name="value"/> without its fraction of a second. DATETIME columns round fractions,
    /// so a time written as it is could land up to half a second ahead and not be due yet "now".
    /// </summary>
    private static DateTime WholeSeconds(DateTime value) => value.AddTicks(-(value.Ticks % TimeSpan.TicksPerSecond));

    public async Task<IReadOnlyList<string>> DueAsync(DateTime now, int limit, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        return (await connection.QueryAsync<string>(new CommandDefinition("""
            SELECT id FROM email_outbox WHERE status = 'queued' AND next_attempt_at <= @now
            ORDER BY next_attempt_at, id LIMIT @limit
            """, new { now, limit }, cancellationToken: cancellationToken))).AsList();
    }

    public async Task<EmailDelivery> DeliverAsync(string id, IEmailTransport transport, DateTime now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transport);
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<OutboxRow>(new CommandDefinition("""
            SELECT id, to_email, subject, body_text, attempts FROM email_outbox
            WHERE id = @id AND status = 'queued' AND next_attempt_at <= @now
            FOR UPDATE SKIP LOCKED
            """, new { id, now }, transaction, cancellationToken: cancellationToken));
        if (row is null)
        {
            return EmailDelivery.None;
        }

        EmailDelivery outcome;
        try
        {
            await transport.SendAsync(new OutgoingEmail(row.ToEmail, row.Subject, row.BodyText), cancellationToken);
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE email_outbox SET status = 'sent', attempts = attempts + 1, sent_at = @now, last_error = NULL WHERE id = @id",
                new { id, now }, transaction, cancellationToken: cancellationToken));
            outcome = EmailDelivery.Sent;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            var attempts = row.Attempts + 1;
            var wait = EmailRetry.After(attempts);
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE email_outbox
                SET attempts = @attempts, last_error = @error, status = @status, next_attempt_at = @next
                WHERE id = @id
                """,
                new
                {
                    id,
                    attempts,
                    error = EmailRetry.Describe(exception),
                    status = wait is null ? "failed" : "queued",
                    next = WholeSeconds(now + (wait ?? TimeSpan.Zero)),
                },
                transaction, cancellationToken: cancellationToken));
            outcome = wait is null ? EmailDelivery.Failed : EmailDelivery.Retry;
        }

        await transaction.CommitAsync(cancellationToken);
        return outcome;
    }

    private sealed class OutboxRow
    {
        public string Id { get; init; } = string.Empty;
        public string ToEmail { get; init; } = string.Empty;
        public string Subject { get; init; } = string.Empty;
        public string BodyText { get; init; } = string.Empty;
        public int Attempts { get; init; }
    }
}
