using Dapper;
using NexoraRent.Core.Messages;
using NexoraRent.Infrastructure.Data;

namespace NexoraRent.Infrastructure.Messages;

/// <summary>Mirrors <c>contact.routes.js</c> and the message routes of <c>admin.routes.js</c>.</summary>
public sealed class ContactMessageRepository(MySqlConnectionFactory connections) : IContactMessageRepository
{
    public async Task<string> CreateAsync(string tenantId, NewContactMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var id = Guid.NewGuid().ToString();

        await using var connection = await connections.OpenAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            "INSERT INTO contact_messages (id, tenant_id, name, email, phone, subject, message) VALUES (@id, @tenantId, @Name, @Email, @Phone, @Subject, @Message)",
            new { id, tenantId, message.Name, message.Email, message.Phone, message.Subject, message.Message },
            cancellationToken: cancellationToken));
        return id;
    }

    public async Task<IReadOnlyList<ContactMessage>> ListAsync(string tenantId, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);

        // The id breaks ties between messages sent in the same second.
        var rows = await connection.QueryAsync<ContactMessage>(new CommandDefinition(
            "SELECT id, name, email, phone, subject, message, is_read, created_at FROM contact_messages WHERE tenant_id = @tenantId ORDER BY created_at DESC, id",
            new { tenantId },
            cancellationToken: cancellationToken));
        return [.. rows];
    }

    public async Task<bool> MarkReadAsync(string tenantId, string id, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);

        // Matched, not changed, rows: marking a read message again still finds it.
        return await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            """
            UPDATE contact_messages SET is_read = true WHERE tenant_id = @tenantId AND id = @id;
            SELECT COUNT(*) FROM contact_messages WHERE tenant_id = @tenantId AND id = @id
            """,
            new { tenantId, id },
            cancellationToken: cancellationToken)) > 0;
    }
}
