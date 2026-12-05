using Dapper;
using Microsoft.Extensions.DependencyInjection;
using NexoraRent.Core.Email;
using NexoraRent.Infrastructure.Email;

namespace NexoraRent.IntegrationTests;

/// <summary>The email outbox (ADR 22): one email per event, retried after a failure, sent once.</summary>
public class EmailOutboxTests(ApiFixture api)
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_email_is_queued_once_retried_after_a_failure_and_sent_once()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        await using var db = await api.OpenDatabaseAsync();
        var now = DateTime.UtcNow;
        var key = $"test:{Guid.NewGuid()}";
        var email = new OutgoingEmail("owner@example.test", "Subject", "Body");

        // The same event queued twice is one email.
        for (var i = 0; i < 2; i++)
        {
            await using var transaction = await db.BeginTransactionAsync(Cancel);
            await EmailOutbox.EnqueueAsync(db, transaction, world.Ids.Tenant, "test", key, email, now, Cancel);
            await transaction.CommitAsync(Cancel);
        }

        var id = await db.ExecuteScalarAsync<string>("SELECT id FROM email_outbox WHERE dedupe_key = @key", new { key });
        Assert.NotNull(id);
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM email_outbox WHERE dedupe_key = @key", new { key }));

        await using var scope = api.Services.CreateAsyncScope();
        var outbox = scope.ServiceProvider.GetRequiredService<IEmailOutbox>();
        Assert.Contains(id, await outbox.DueAsync(now, 1000, Cancel));

        // The mail server is down: tried again in a minute, with the error kept.
        Assert.Equal(EmailDelivery.Retry, await outbox.DeliverAsync(id, new Transport(fail: true), now, Cancel));
        var failed = await db.QuerySingleAsync<(string Status, int Attempts, string Error)>(
            "SELECT status, attempts, last_error FROM email_outbox WHERE id = @id", new { id });
        Assert.Equal(("queued", 1), (failed.Status, failed.Attempts));
        Assert.Contains("mail server down", failed.Error, StringComparison.Ordinal);
        Assert.Equal(EmailDelivery.None, await outbox.DeliverAsync(id, new Transport(fail: false), now, Cancel));

        // A minute later it goes out, once.
        var sender = new Transport(fail: false);
        Assert.Equal(EmailDelivery.Sent, await outbox.DeliverAsync(id, sender, now.AddMinutes(2), Cancel));
        Assert.Equal(EmailDelivery.None, await outbox.DeliverAsync(id, sender, now.AddMinutes(3), Cancel));
        Assert.Equal([email], sender.Sent);
        Assert.Equal("sent", await db.ExecuteScalarAsync<string>("SELECT status FROM email_outbox WHERE id = @id", new { id }));
    }

    private sealed class Transport(bool fail) : IEmailTransport
    {
        public List<OutgoingEmail> Sent { get; } = [];

        public Task SendAsync(OutgoingEmail email, CancellationToken cancellationToken)
        {
            if (fail)
            {
                throw new InvalidOperationException("mail server down");
            }

            Sent.Add(email);
            return Task.CompletedTask;
        }
    }
}
