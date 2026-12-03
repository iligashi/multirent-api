using System.Text.Json;
using Dapper;
using NexoraRent.Infrastructure.Migrations;

namespace NexoraRent.IntegrationTests;

/// <summary>Migration 017 peels the quotes the Settings page added on every save, and nothing else.</summary>
public class SettingsUnquoteMigrationTests(ApiFixture api)
{
    [Fact]
    public async Task Over_quoted_text_settings_are_restored_and_every_other_value_is_left_alone()
    {
        static string Json(object value) => JsonSerializer.Serialize(value);
        var prefix = $"zz{Guid.NewGuid():N}"[..12];
        var values = new Dictionary<string, (string Stored, string Expected)>
        {
            ["layers"] = (Json(Json(Json("Nexora"))), Json("Nexora")),
            ["clean"] = (Json("Nexora"), Json("Nexora")),
            ["number"] = ("60", "60"),
            ["number_text"] = (Json("60"), Json("60")),
            ["object"] = ("""{"a":1}""", """{"a":1}"""),
            ["not_json"] = ("not json", "not json"),
            ["inner_quotes"] = (Json("\"Best\" Cars"), Json("\"Best\" Cars")),
        };

        await using var db = await api.OpenDatabaseAsync();
        foreach (var (key, (stored, _)) in values)
        {
            await db.ExecuteAsync("INSERT INTO settings (tenant_id, `key`, value) VALUES (@tenantId, @key, @stored)",
                new { tenantId = TestData.TenantId, key = $"{prefix}_{key}", stored });
        }

        try
        {
            var migration = MigrationRunner.All.Single(m => m.Name == "017_settings_unquote.sql");
            await db.ExecuteAsync(migration.Sql);

            foreach (var (key, (_, expected)) in values)
            {
                Assert.Equal(expected, await db.ExecuteScalarAsync<string>(
                    "SELECT value FROM settings WHERE tenant_id = @tenantId AND `key` = @key",
                    new { tenantId = TestData.TenantId, key = $"{prefix}_{key}" }));
            }
        }
        finally
        {
            await db.ExecuteAsync("DELETE FROM settings WHERE tenant_id = @tenantId AND `key` LIKE @like",
                new { tenantId = TestData.TenantId, like = $"{prefix}%" });
        }
    }
}
