using Dapper;

namespace NexoraRent.ParityTests;

/// <summary>
/// Compares <c>/admin/maintenance</c> on Express and .NET. Types and records made here are named
/// or noted <c>Parity made …</c> and removed afterwards, with the expenses completing them adds.
/// </summary>
[Collection(ParityEnvironment.SharedDatabase)]
public class AdminMaintenanceParityTests
{
    private const string MadePrefix = "Parity made";
    private const string OilChangeId = "dddddddd-0000-4000-8000-000000000401";
    private const string InspectionId = "dddddddd-0000-4000-8000-000000000402";

    /// <summary>Each API creates or touches its own row.</summary>
    private static readonly HashSet<string> WrittenKeys = new(StringComparer.Ordinal) { "id", "created_at", "updated_at" };

    [Fact]
    public async Task Access_rules_match()
    {
        var customer = await AdminParity.TokenForRoleAsync("customer");
        var staff = await AdminParity.TokenForRoleAsync("staff");

        await AdminParity.AssertSameAsync(HttpMethod.Get, "/api/v1/admin/maintenance/types", null, token: null);
        await AdminParity.AssertSameAsync(HttpMethod.Get, "/api/v1/admin/maintenance/alerts", null, customer);
        await AdminParity.AssertSameAsync(HttpMethod.Post, "/api/v1/admin/maintenance/types", "{}", staff);
        await AdminParity.AssertSameAsync(HttpMethod.Put, $"/api/v1/admin/maintenance/records/{Guid.NewGuid()}/complete", "{}", staff);
    }

    [Fact]
    public async Task Reads_match()
    {
        var staff = await AdminParity.TokenForRoleAsync("staff");
        var car = await ParityCarAsync();

        // Express leaves the order of equal names to MySQL; .NET breaks ties by id.
        await AdminParity.AssertSameAsync(HttpMethod.Get, "/api/v1/admin/maintenance/types", null, staff, ignoreArrayOrder: true);
        foreach (var path in new[]
        {
            $"/api/v1/admin/maintenance/records?car_id={car}",
            $"/api/v1/admin/maintenance/records?car_id={car}&status=completed",
            $"/api/v1/admin/maintenance/records?car_id={car}&limit=1&page=2",
            "/api/v1/admin/maintenance/records?status=no-such-status",
            $"/api/v1/admin/maintenance/car/{car}",
            "/api/v1/admin/maintenance/alerts",
        })
        {
            await AdminParity.AssertSameAsync(HttpMethod.Get, path, null, staff, ignoreArrayOrder: path.EndsWith("/alerts", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Types_are_created_and_changed_alike()
    {
        var owner = await AdminParity.TokenForRoleAsync("owner");
        try
        {
            await AdminParity.AssertSameAsync(HttpMethod.Post, "/api/v1/admin/maintenance/types", """{"description":"No name"}""", owner);
            var (expressType, dotnetType) = await CreatePairAsync(
                "/api/v1/admin/maintenance/types",
                $$"""{"name":"{{MadePrefix}} tires","description":"","interval_days":180,"interval_km":0}""",
                "type",
                owner);
            foreach (var body in new[] { """{"interval_days":120,"description":"Twice a year"}""", """{"interval_km":null}""", "{}" })
            {
                await AssertPairAsync(HttpMethod.Put, "/api/v1/admin/maintenance/types/{0}", expressType, dotnetType, body, owner);
            }

            await AdminParity.AssertSameAsync(HttpMethod.Put, $"/api/v1/admin/maintenance/types/{Guid.NewGuid()}", "{}", owner);
        }
        finally
        {
            await CleanUpAsync();
        }
    }

    [Fact]
    public async Task Records_are_created_changed_and_completed_alike()
    {
        var owner = await AdminParity.TokenForRoleAsync("owner");
        var car = await ParityCarAsync();
        try
        {
            const string records = "/api/v1/admin/maintenance/records";
            await AdminParity.AssertSameAsync(HttpMethod.Post, records, $$"""{"car_id":"{{car}}","scheduled_date":"2026-12-01"}""", owner);
            // An unknown car is a 500 with the SQL error on Express and a 400 on .NET (Known differences).
            var (expressOil, dotnetOil) = await CreatePairAsync(
                records,
                $$"""{"car_id":"{{car}}","maintenance_type_id":"{{OilChangeId}}","scheduled_date":"2026-12-01","notes":"{{MadePrefix}} oil","vendor":""}""",
                "record",
                owner);
            var (expressInspection, dotnetInspection) = await CreatePairAsync(
                records,
                $$"""{"car_id":"{{car}}","maintenance_type_id":"{{InspectionId}}","scheduled_date":"2026-12-02","notes":"{{MadePrefix}} inspection"}""",
                "record",
                owner);
            foreach (var body in new[]
            {
                """{"vendor":"Parity Garage","cost":"45.5","mileage_at_service":"12000"}""",
                """{"status":"in_progress","scheduled_date":"2026-12-03"}""",
                """{"status":"completed"}""",
                "{}",
            })
            {
                await AssertPairAsync(HttpMethod.Put, "/api/v1/admin/maintenance/records/{0}", expressOil, dotnetOil, body, owner);
            }

            // Completing twice is refused; completing with a cost adds the same expense on each side.
            await AssertPairAsync(HttpMethod.Put, "/api/v1/admin/maintenance/records/{0}/complete", expressOil, dotnetOil, "{}", owner);
            await AssertPairAsync(
                HttpMethod.Put, "/api/v1/admin/maintenance/records/{0}/complete", expressInspection, dotnetInspection,
                """{"cost":120,"mileage_at_service":15000}""", owner);
            Assert.Equal(2, await CountCompletionExpensesAsync(InspectionId));

            await AdminParity.AssertSameAsync(HttpMethod.Put, $"/api/v1/admin/maintenance/records/{Guid.NewGuid()}/complete", "{}", owner);
            await AdminParity.AssertSameAsync(HttpMethod.Put, $"/api/v1/admin/maintenance/records/{Guid.NewGuid()}", """{"notes":"x"}""", owner);
        }
        finally
        {
            await CleanUpAsync();
        }
    }

    /// <summary>Sends the same change to a row each API made and compares the answers.</summary>
    private static async Task AssertPairAsync(HttpMethod method, string pathFormat, string expressId, string dotnetId, string body, string token)
    {
        var express = await AdminParity.SendAsync(ParityEnvironment.ExpressUrl!, method, string.Format(System.Globalization.CultureInfo.InvariantCulture, pathFormat, expressId), body, token);
        var dotnet = await AdminParity.SendAsync(ParityEnvironment.DotnetUrl!, method, string.Format(System.Globalization.CultureInfo.InvariantCulture, pathFormat, dotnetId), body, token);
        Assert.True(express.Status == dotnet.Status, $"{method} {pathFormat} {body}: {express.Status} vs {dotnet.Status}{Environment.NewLine}{express.Body}{Environment.NewLine}{dotnet.Body}");
        var differences = JsonParity.Compare(express.Body, dotnet.Body, ignoredKeys: WrittenKeys);
        Assert.True(differences.Count == 0, $"{method} {pathFormat} {body}: {string.Join("; ", differences)}");
    }

    private static async Task<string> ParityCarAsync()
    {
        await using var db = await ParityEnvironment.OpenDatabaseAsync();
        return await db.QuerySingleAsync<string>("SELECT car_id FROM maintenance_records WHERE id = 'dddddddd-0000-4000-8000-000000000411'");
    }

    /// <summary>Creates the same row on each API, compares the answers and returns the two ids.</summary>
    private static async Task<(string Express, string Dotnet)> CreatePairAsync(string path, string body, string property, string token)
    {
        var express = await AdminParity.SendAsync(ParityEnvironment.ExpressUrl!, HttpMethod.Post, path, body, token);
        var dotnet = await AdminParity.SendAsync(ParityEnvironment.DotnetUrl!, HttpMethod.Post, path, body, token);
        Assert.True(express.Status == 201 && dotnet.Status == 201, $"POST {path} {body}: {express.Status} vs {dotnet.Status}{Environment.NewLine}{express.Body}{Environment.NewLine}{dotnet.Body}");
        var differences = JsonParity.Compare(express.Body, dotnet.Body, ignoredKeys: WrittenKeys);
        Assert.True(differences.Count == 0, $"POST {path} {body}: {string.Join("; ", differences)}");
        return (express.Body.GetProperty(property).GetProperty("id").GetString()!, dotnet.Body.GetProperty(property).GetProperty("id").GetString()!);
    }

    private static async Task<int> CountCompletionExpensesAsync(string typeId)
    {
        await using var db = await ParityEnvironment.OpenDatabaseAsync();
        return await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM car_expenses WHERE description = @description", new { description = $"Maintenance: {typeId}" });
    }

    private static async Task CleanUpAsync()
    {
        await using var db = await ParityEnvironment.OpenDatabaseAsync();
        await db.ExecuteAsync("DELETE FROM car_expenses WHERE description IN (@oil, @inspection)", new { oil = $"Maintenance: {OilChangeId}", inspection = $"Maintenance: {InspectionId}" });
        await db.ExecuteAsync("DELETE FROM maintenance_records WHERE notes LIKE @prefix", new { prefix = MadePrefix + "%" });
        await db.ExecuteAsync("DELETE FROM maintenance_types WHERE name LIKE @prefix", new { prefix = MadePrefix + "%" });
    }
}
