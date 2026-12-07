using Dapper;
using NexoraRent.Core.Settings;
using NexoraRent.Infrastructure.Data;

namespace NexoraRent.Infrastructure.Settings;

/// <summary>The company, brand and public settings a store's profile is built from (ADR 25).</summary>
public sealed class StorefrontProfileRepository(MySqlConnectionFactory connections) : IStorefrontProfileRepository
{
    private static readonly string[] PublicKeys = [.. StorefrontProfile.Keys];

    public async Task<StorefrontSource?> GetAsync(string tenantId, string? brandId, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);

        // The brand is looked up within the company, so a brand id of another company finds nothing.
        var names = await connection.QuerySingleOrDefaultAsync<(string TenantName, string? BrandName)?>(new CommandDefinition(
            """
            SELECT t.name, b.name
            FROM tenants t
            LEFT JOIN brands b ON b.tenant_id = t.id AND b.id = @brandId
            WHERE t.id = @tenantId
            """,
            new { tenantId, brandId }, cancellationToken: cancellationToken));
        if (names is not { } found)
        {
            return null;
        }

        // Only the public keys are read: other settings never leave the database for a store. An
        // array, so Dapper expands the IN list (IReadOnlyList<string> is stored as JSON here).
        var rows = await connection.QueryAsync<(string Key, string Value)>(new CommandDefinition(
            "SELECT `key`, value FROM settings WHERE tenant_id = @tenantId AND `key` IN @keys",
            new { tenantId, keys = PublicKeys }, cancellationToken: cancellationToken));

        return new StorefrontSource(found.TenantName, found.BrandName, rows.ToDictionary(row => row.Key, row => row.Value, StringComparer.Ordinal));
    }
}
