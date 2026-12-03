using System.Text.Json;
using Dapper;
using NexoraRent.Infrastructure.Migrations;

namespace NexoraRent.IntegrationTests;

/// <summary>
/// Migration 017 peels the quotes the Settings page added on every save, only on the keys that
/// page saved, and nothing else.
/// </summary>
public class SettingsUnquoteMigrationTests(ApiFixture api)
{
    [Fact]
    public async Task Over_quoted_page_settings_are_restored_and_every_other_value_is_left_alone()
    {
        static string Json(object value) => JsonSerializer.Serialize(value);
        var layered = Json(Json(Json("Nexora")));
        var values = new Dictionary<string, (string Stored, string Expected)>
        {
            ["company_name"] = (layered, Json("Nexora")),
            ["company_phone"] = (Json("+383 44 000 000"), Json("+383 44 000 000")),
            ["company_city"] = (Json("60"), Json("60")),
            ["company_email"] = ("not json", "not json"),
            ["company_address"] = (Json("\"Best\" Cars"), Json("\"Best\" Cars")),
            ["facebook"] = ("""{"a":1}""", """{"a":1}"""),
            ["instagram"] = ("60", "60"),
            // A key the Settings page never saved keeps its layers: its text may be meant.
            ["invoice_footer"] = (layered, layered),
        };

        // A company of its own, so the migration's passes touch only rows this test planted.
        var tenantId = Guid.NewGuid().ToString();
        await using var db = await api.OpenDatabaseAsync();
        await db.ExecuteAsync("""
            INSERT INTO tenants (id, slug, name, status, created_at)
              VALUES (@tenantId, @slug, 'Settings unquote test', 'active', CURRENT_TIMESTAMP + INTERVAL 1 DAY)
            """, new { tenantId, slug = $"zz-{tenantId[..8]}" });

        try
        {
            foreach (var (key, (stored, _)) in values)
            {
                await db.ExecuteAsync("INSERT INTO settings (tenant_id, `key`, value) VALUES (@tenantId, @key, @stored)",
                    new { tenantId, key, stored });
            }

            var migration = MigrationRunner.All.Single(m => m.Name == "017_settings_unquote.sql");
            await db.ExecuteAsync(migration.Sql);

            foreach (var (key, (_, expected)) in values)
            {
                Assert.Equal(expected, await db.ExecuteScalarAsync<string>(
                    "SELECT value FROM settings WHERE tenant_id = @tenantId AND `key` = @key", new { tenantId, key }));
            }
        }
        finally
        {
            await db.ExecuteAsync("DELETE FROM settings WHERE tenant_id = @tenantId; DELETE FROM tenants WHERE id = @tenantId;",
                new { tenantId });
        }
    }
}
