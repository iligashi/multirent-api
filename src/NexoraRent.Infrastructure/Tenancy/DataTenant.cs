using Dapper;
using NexoraRent.Core.Tenancy;
using NexoraRent.Infrastructure.Data;

namespace NexoraRent.Infrastructure.Tenancy;

/// <summary>
/// Reads the first tenant once and keeps it: tenants are never deleted while the transitional rule
/// applies, and a later tenant cannot become the first.
/// </summary>
public sealed class DataTenant(MySqlConnectionFactory connections) : IDataTenant
{
    private string? id;

    public async ValueTask<string?> IdAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref id) is { } known)
        {
            return known;
        }

        await using var connection = await connections.OpenAsync(cancellationToken);
        var first = await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT id FROM tenants ORDER BY created_at, id LIMIT 1", cancellationToken: cancellationToken));
        if (first is not null)
        {
            Volatile.Write(ref id, first);
        }

        return first;
    }
}
