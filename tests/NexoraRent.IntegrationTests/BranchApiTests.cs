using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Dapper;

namespace NexoraRent.IntegrationTests;

/// <summary>
/// <c>/branches</c> and <c>/admin/branches</c> (ADR 14). Each test names its branches with a
/// marker of its own and deletes them at the end, so the seeded branches stay as they are.
/// </summary>
public class BranchApiTests(ApiFixture api)
{
    private const string AdminBranches = "/api/v1/admin/branches";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static string Owner => TestData.AccessToken(TestData.OwnerId);

    private static string Staff => TestData.AccessToken(TestData.StaffId);

    [Fact]
    public async Task The_store_lists_open_branches_and_staff_see_closed_ones_too()
    {
        var store = Names((await ReadAsync(await SendAsync(HttpMethod.Get, "/api/v1/branches", null))).GetProperty("branches"));
        Assert.Contains("Drenas Center", store);
        Assert.DoesNotContain("Closed Office", store);

        // The route and key from before ADR 14 still answer, with the same open branches.
        var legacy = Names((await ReadAsync(await SendAsync(HttpMethod.Get, "/api/v1/locations", null))).GetProperty("locations"));
        Assert.Equal(store, legacy);

        var admin = (await ReadAsync(await SendAsync(HttpMethod.Get, AdminBranches, Staff))).GetProperty("branches");
        var closed = admin.EnumerateArray().Single(b => b.GetProperty("id").GetString() == TestData.ClosedLocationId);
        Assert.False(closed.GetProperty("is_active").GetBoolean());
    }

    [Fact]
    public async Task Only_staff_who_manage_settings_add_or_change_branches()
    {
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Post, AdminBranches, Staff, """{"name":"Nope"}""")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await SendAsync(HttpMethod.Put, $"{AdminBranches}/{TestData.DrenasId}", Staff, """{"name":"Nope","is_active":true}""")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Post, AdminBranches, null, """{"name":"Nope"}""")).StatusCode);
    }

    [Fact]
    public async Task A_branch_is_added_changed_and_closed_and_a_closed_branch_takes_no_bookings()
    {
        var marker = $"Branch {Guid.NewGuid():N}"[..20];
        try
        {
            var created = await SendAsync(HttpMethod.Post, AdminBranches, Owner,
                $$"""{"name":"{{marker}}","address":"Rruga 1","city":"Peja","lat":42.66,"lng":20.29}""");
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var branch = (await ReadAsync(created)).GetProperty("branch");
            var id = branch.GetProperty("id").GetString()!;
            Assert.True(branch.GetProperty("is_active").GetBoolean());
            Assert.Equal(42.66m, branch.GetProperty("lat").GetDecimal());
            Assert.Contains(marker, Names((await ReadAsync(await SendAsync(HttpMethod.Get, "/api/v1/branches", null))).GetProperty("branches")));

            var changed = (await ReadAsync(await SendAsync(HttpMethod.Put, $"{AdminBranches}/{id}", Owner,
                $$"""{"name":"{{marker}}","city":"Prizren","is_active":false}"""))).GetProperty("branch");
            Assert.Equal("Prizren", changed.GetProperty("city").GetString());
            Assert.Equal(JsonValueKind.Null, changed.GetProperty("address").ValueKind);
            Assert.Equal(JsonValueKind.Null, changed.GetProperty("lat").ValueKind);
            Assert.False(changed.GetProperty("is_active").GetBoolean());

            Assert.DoesNotContain(marker, Names((await ReadAsync(await SendAsync(HttpMethod.Get, "/api/v1/branches", null))).GetProperty("branches")));
            var booking = await SendAsync(HttpMethod.Post, "/api/v1/reservations", null, JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["car_id"] = TestData.SkodaId,
                ["pickup_location"] = id,
                ["dropoff_location"] = id,
                ["pickup_date"] = "2033-05-01T10:00:00",
                ["dropoff_date"] = "2033-05-03T10:00:00",
                ["guest_name"] = "Branch Test",
                ["guest_email"] = "branch.test@example.test",
                ["guest_phone"] = "+38344000000",
            }));
            Assert.Equal(HttpStatusCode.BadRequest, booking.StatusCode);
            Assert.Equal("Pickup and dropoff locations must be active", await ErrorAsync(booking));
        }
        finally
        {
            await using var db = await api.OpenDatabaseAsync();
            await db.ExecuteAsync("DELETE FROM branches WHERE tenant_id = @tenantId AND name = @marker", new { tenantId = TestData.TenantId, marker });
        }
    }

    [Fact]
    public async Task Names_are_unique_per_company_whatever_the_case()
    {
        var marker = $"Branch {Guid.NewGuid():N}"[..20];
        try
        {
            var first = (await ReadAsync(await SendAsync(HttpMethod.Post, AdminBranches, Owner, $$"""{"name":"{{marker}}"}"""))).GetProperty("branch");

            var duplicate = await SendAsync(HttpMethod.Post, AdminBranches, Owner, $$"""{"name":"{{marker.ToUpperInvariant()}}"}""");
            Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

            var renamed = await SendAsync(HttpMethod.Put, $"{AdminBranches}/{TestData.DrenasId}", Owner, $$"""{"name":"{{marker}}","is_active":true}""");
            Assert.Equal(HttpStatusCode.Conflict, renamed.StatusCode);

            // Saving a branch under its own name is not a clash.
            var same = await SendAsync(HttpMethod.Put, $"{AdminBranches}/{first.GetProperty("id").GetString()}", Owner, $$"""{"name":"{{marker}}","is_active":true}""");
            Assert.Equal(HttpStatusCode.OK, same.StatusCode);
        }
        finally
        {
            await using var db = await api.OpenDatabaseAsync();
            await db.ExecuteAsync("DELETE FROM branches WHERE tenant_id = @tenantId AND name = @marker", new { tenantId = TestData.TenantId, marker });
        }
    }

    [Fact]
    public async Task Bad_input_and_unknown_branches_are_refused()
    {
        var bad = await SendAsync(HttpMethod.Post, AdminBranches, Owner, """{"name":"Lost","lat":91,"lng":0}""");
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Equal("lat must be a number from -90 to 90", await ErrorAsync(bad));

        var missing = await SendAsync(HttpMethod.Put, $"{AdminBranches}/{Guid.NewGuid()}", Owner, """{"name":"Lost","is_active":true}""");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("Branch not found", await ErrorAsync(missing));
    }

    private static List<string?> Names(JsonElement branches) => [.. branches.EnumerateArray().Select(b => b.GetProperty("name").GetString())];

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? token, string? json = null)
    {
        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        if (json is not null)
        {
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        return await api.CreateClient().SendAsync(request, Cancel);
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>(Cancel);

    private static async Task<string?> ErrorAsync(HttpResponseMessage response) =>
        (await ReadAsync(response)).GetProperty("error").GetString();
}
