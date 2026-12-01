using Dapper;
using NexoraRent.Core.Settings;
using NexoraRent.Infrastructure.Data;

namespace NexoraRent.Infrastructure.Settings;

/// <summary>Mirrors the settings routes of <c>server/src/routes/admin.routes.js</c>.</summary>
public sealed class SettingsRepository(MySqlConnectionFactory connections) : ISettingsRepository
{
    public async Task<IReadOnlyDictionary<string, string>> ListAsync(string tenantId, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<(string Key, string Value)>(new CommandDefinition(
            "SELECT `key`, value FROM settings WHERE tenant_id = @tenantId ORDER BY `key`", new { tenantId }, cancellationToken: cancellationToken));

        var settings = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in rows)
        {
            settings[key] = value;
        }

        return settings;
    }

    public async Task SaveAsync(string tenantId, IReadOnlyList<SettingValue> settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.Count == 0)
        {
            return;
        }

        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        // One statement per setting, as Express does, but all or nothing. The primary key is
        // (tenant_id, key), so only this tenant's value can be replaced.
        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO settings (tenant_id, `key`, value) VALUES (@TenantId, @Key, @Json)
            ON DUPLICATE KEY UPDATE value = VALUES(value)
            """,
            settings.Select(setting => new { TenantId = tenantId, setting.Key, setting.Json }),
            transaction,
            cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
    }
}
