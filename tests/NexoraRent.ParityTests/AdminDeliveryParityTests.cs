using Dapper;

namespace NexoraRent.ParityTests;

/// <summary>
/// Compares <c>/admin/deliveries</c> on Express and .NET. Deliveries made here are noted
/// <c>Parity made …</c> and removed afterwards (their positions go with them).
/// </summary>
[Collection(ParityEnvironment.SharedDatabase)]
public class AdminDeliveryParityTests
{
    private const string MadePrefix = "Parity made";
    private const string ReservationId = "dddddddd-0000-4000-8000-0000000000e3";
    private const string DriverId = "dddddddd-0000-4000-8000-000000000003";
    private const string AssignedId = "dddddddd-0000-4000-8000-000000000501";
    private const string Deliveries = "/api/v1/admin/deliveries";

    /// <summary>Each API creates or stamps its own row.</summary>
    private static readonly HashSet<string> WrittenKeys = new(StringComparer.Ordinal) { "id", "created_at", "started_at", "completed_at", "recorded_at" };

    [Fact]
    public async Task Access_rules_match()
    {
        var customer = await AdminParity.TokenForRoleAsync("customer");

        await AdminParity.AssertSameAsync(HttpMethod.Get, Deliveries, null, token: null);
        await AdminParity.AssertSameAsync(HttpMethod.Get, $"{Deliveries}/drivers", null, customer);
        await AdminParity.AssertSameAsync(HttpMethod.Post, $"{Deliveries}/{AssignedId}/location", """{"lat":1,"lng":1}""", customer);
    }

    [Fact]
    public async Task Reads_match()
    {
        var staff = await AdminParity.TokenForRoleAsync("staff");

        foreach (var path in new[]
        {
            Deliveries,
            $"{Deliveries}?status=completed",
            $"{Deliveries}?limit=1&page=2",
            $"{Deliveries}?status=no-such-status",
            $"{Deliveries}/drivers",
            $"{Deliveries}/reservations",
            $"{Deliveries}/{AssignedId}/locations",
            $"{Deliveries}/{AssignedId}/location/latest",
            $"{Deliveries}/{Guid.NewGuid()}/locations",
            $"{Deliveries}/{Guid.NewGuid()}/location/latest",
        })
        {
            // Express leaves the order of equal first names and pickup dates to MySQL; .NET breaks ties by id.
            var unordered = path.EndsWith("/drivers", StringComparison.Ordinal) || path.EndsWith("/reservations", StringComparison.Ordinal);
            await AdminParity.AssertSameAsync(HttpMethod.Get, path, null, staff, ignoreArrayOrder: unordered);
        }
    }

    [Fact]
    public async Task Deliveries_are_created_moved_and_tracked_alike()
    {
        var staff = await AdminParity.TokenForRoleAsync("staff");
        try
        {
            await AdminParity.AssertSameAsync(HttpMethod.Post, Deliveries, $$"""{"reservation_id":"{{ReservationId}}","driver_id":"{{DriverId}}"}""", staff);
            var (express, dotnet) = await CreatePairAsync(
                $$"""{"reservation_id":"{{ReservationId}}","driver_id":"{{DriverId}}","type":"delivery","destination_lat":"42.5","destination_lng":21.25,"destination_address":"","notes":"{{MadePrefix}} delivery"}""",
                staff);

            foreach (var body in new[] { """{"status":"en_route"}""", """{"status":"arrived"}""", """{"status":"completed"}""", """{"status":"lost"}""", "{}" })
            {
                await AssertPairAsync(HttpMethod.Put, "/status", express, dotnet, body, staff);
            }

            // Positions are a second apart, so newest-first has no ties on either side.
            await AssertPairAsync(HttpMethod.Post, "/location", express, dotnet, """{"lat":42.61,"lng":"21.2","speed":35.5,"heading":180}""", staff);
            await Task.Delay(TimeSpan.FromSeconds(1.1), TestContext.Current.CancellationToken);
            foreach (var body in new[] { """{"lat":42.62,"lng":21.21}""", """{"lat":0,"lng":21}""", """{"lng":21}""" })
            {
                await AssertPairAsync(HttpMethod.Post, "/location", express, dotnet, body, staff);
            }

            await AssertPairAsync(HttpMethod.Get, "/locations", express, dotnet, null, staff);
            await AssertPairAsync(HttpMethod.Get, "/location/latest", express, dotnet, null, staff);

            await AdminParity.AssertSameAsync(HttpMethod.Put, $"{Deliveries}/{Guid.NewGuid()}/status", """{"status":"arrived"}""", staff);
            await AdminParity.AssertSameAsync(HttpMethod.Put, $"{Deliveries}/{Guid.NewGuid()}/status", """{"status":"lost"}""", staff);
            await AdminParity.AssertSameAsync(HttpMethod.Post, $"{Deliveries}/{Guid.NewGuid()}/location", """{"lat":42,"lng":21}""", staff);
        }
        finally
        {
            await using var db = await ParityEnvironment.OpenDatabaseAsync();
            await db.ExecuteAsync("DELETE FROM delivery_assignments WHERE notes LIKE @prefix", new { prefix = MadePrefix + "%" });
        }
    }

    /// <summary>Creates the same delivery on each API, compares the answers and returns the two ids.</summary>
    private static async Task<(string Express, string Dotnet)> CreatePairAsync(string body, string token)
    {
        var express = await AdminParity.SendAsync(ParityEnvironment.ExpressUrl!, HttpMethod.Post, Deliveries, body, token);
        var dotnet = await AdminParity.SendAsync(ParityEnvironment.DotnetUrl!, HttpMethod.Post, Deliveries, body, token);
        Assert.True(express.Status == 201 && dotnet.Status == 201, $"POST {body}: {express.Status} vs {dotnet.Status}{Environment.NewLine}{express.Body}{Environment.NewLine}{dotnet.Body}");
        var differences = JsonParity.Compare(express.Body, dotnet.Body, ignoredKeys: WrittenKeys);
        Assert.True(differences.Count == 0, $"POST {body}: {string.Join("; ", differences)}");
        return (express.Body.GetProperty("delivery").GetProperty("id").GetString()!, dotnet.Body.GetProperty("delivery").GetProperty("id").GetString()!);
    }

    /// <summary>Sends the same request about a delivery each API made and compares the answers.</summary>
    private static async Task AssertPairAsync(HttpMethod method, string suffix, string expressId, string dotnetId, string? body, string token)
    {
        var express = await AdminParity.SendAsync(ParityEnvironment.ExpressUrl!, method, $"{Deliveries}/{expressId}{suffix}", body, token);
        var dotnet = await AdminParity.SendAsync(ParityEnvironment.DotnetUrl!, method, $"{Deliveries}/{dotnetId}{suffix}", body, token);
        Assert.True(express.Status == dotnet.Status, $"{method} {suffix} {body}: {express.Status} vs {dotnet.Status}{Environment.NewLine}{express.Body}{Environment.NewLine}{dotnet.Body}");
        var differences = JsonParity.Compare(express.Body, dotnet.Body, ignoredKeys: WrittenKeys);
        Assert.True(differences.Count == 0, $"{method} {suffix} {body}: {string.Join("; ", differences)}");
    }
}
