using Dapper;

namespace NexoraRent.ParityTests;

/// <summary>
/// Compares the dashboard, revenue, customer, message and settings routes of <c>/admin</c> on
/// Express and .NET. <c>POST /contact</c> is left out: Express allows 5 per hour, so reruns
/// would compare rate-limit answers; the integration tests cover it.
/// </summary>
[Collection(ParityEnvironment.SharedDatabase)]
public class AdminOverviewParityTests
{
    private const string CustomerId = "dddddddd-0000-4000-8000-000000000001";
    private const string MessageId = "dddddddd-0000-4000-8000-000000000601";
    private const string SettingPrefix = "parity_made_";

    [Fact]
    public async Task Access_rules_match()
    {
        var customer = await AdminParity.TokenForRoleAsync("customer");
        var staff = await AdminParity.TokenForRoleAsync("staff");

        await AdminParity.AssertSameAsync(HttpMethod.Get, "/api/v1/admin/dashboard", null, token: null);
        await AdminParity.AssertSameAsync(HttpMethod.Get, "/api/v1/admin/customers", null, customer);
        await AdminParity.AssertSameAsync(HttpMethod.Put, "/api/v1/admin/settings", """{"parity_made_x":1}""", staff);
    }

    [Fact]
    public async Task Reads_match()
    {
        var staff = await AdminParity.TokenForRoleAsync("staff");

        foreach (var path in new[]
        {
            "/api/v1/admin/dashboard",
            "/api/v1/admin/revenue",
            "/api/v1/admin/revenue?period=7d",
            "/api/v1/admin/revenue?period=90d",
            "/api/v1/admin/revenue?period=forever",
            "/api/v1/admin/customers?limit=100",
            "/api/v1/admin/customers?search=parity-sender&limit=100",
            $"/api/v1/admin/customers/{CustomerId}",
            $"/api/v1/admin/customers/{Guid.NewGuid()}",
            "/api/v1/admin/messages",
            "/api/v1/admin/settings",
        })
        {
            // Express leaves the order of status groups, and of customers who signed up in the same
            // second (the auth parity tests make many), to MySQL; .NET sorts them. Pages are left out
            // for the same reason.
            var unordered = path.EndsWith("/dashboard", StringComparison.Ordinal) || path.Contains("/customers?", StringComparison.Ordinal);
            await AdminParity.AssertSameAsync(HttpMethod.Get, path, null, staff, ignoreArrayOrder: unordered);
        }
    }

    [Fact]
    public async Task Messages_are_marked_read_alike()
    {
        var staff = await AdminParity.TokenForRoleAsync("staff");
        try
        {
            await AdminParity.AssertSameAsync(HttpMethod.Put, $"/api/v1/admin/messages/{MessageId}/read", null, staff);
            await AdminParity.AssertSameAsync(HttpMethod.Get, "/api/v1/admin/messages", null, staff);
        }
        finally
        {
            await using var db = await ParityEnvironment.OpenDatabaseAsync();
            await db.ExecuteAsync("UPDATE contact_messages SET is_read = false WHERE id = @MessageId", new { MessageId });
        }
    }

    [Fact]
    public async Task Settings_are_stored_as_the_same_json()
    {
        var owner = await AdminParity.TokenForRoleAsync("owner");
        const string body = """{"parity_made_text":"Drenas ë <b>","parity_made_number":12.50,"parity_made_tiny":1e-6,"parity_made_huge":1E20,"parity_made_exp":1.25e-7,"parity_made_object":{"open":true,"days":[1, 2]},"parity_made_null":null}""";
        try
        {
            var express = await SaveSettingsAsync(ParityEnvironment.ExpressUrl!, body, owner);
            var dotnet = await SaveSettingsAsync(ParityEnvironment.DotnetUrl!, body, owner);

            Assert.Equal(express, dotnet);
            await AdminParity.AssertSameAsync(HttpMethod.Put, "/api/v1/admin/settings", "{}", owner);
            await AdminParity.AssertSameAsync(HttpMethod.Get, "/api/v1/admin/settings", null, owner);
        }
        finally
        {
            await using var db = await ParityEnvironment.OpenDatabaseAsync();
            await db.ExecuteAsync("DELETE FROM settings WHERE `key` LIKE @prefix", new { prefix = SettingPrefix + "%" });
        }
    }

    /// <summary>Saves the settings through one API and returns what it stored, with its answer.</summary>
    private static async Task<List<string>> SaveSettingsAsync(Uri baseUrl, string body, string token)
    {
        await using var db = await ParityEnvironment.OpenDatabaseAsync();
        await db.ExecuteAsync("DELETE FROM settings WHERE `key` LIKE @prefix", new { prefix = SettingPrefix + "%" });

        var response = await AdminParity.SendAsync(baseUrl, HttpMethod.Put, "/api/v1/admin/settings", body, token);
        var stored = await db.QueryAsync<string>(
            "SELECT CONCAT(`key`, '=', value) FROM settings WHERE `key` LIKE @prefix ORDER BY `key`", new { prefix = SettingPrefix + "%" });
        return [$"{response.Status} {response.Body.GetProperty("message")}", .. stored];
    }
}
