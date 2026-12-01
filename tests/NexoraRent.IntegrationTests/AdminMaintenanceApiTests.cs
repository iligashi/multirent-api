using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Dapper;

namespace NexoraRent.IntegrationTests;

/// <summary>
/// <c>/admin/maintenance</c>. Each test makes its own types on the Fiat, so records filtered to
/// one of those types only see that test's rows.
/// </summary>
public class AdminMaintenanceApiTests(ApiFixture api)
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private HttpClient Client => api.CreateClient();

    private static string Owner => TestData.AccessToken(TestData.OwnerId);

    private static string Staff => TestData.AccessToken(TestData.StaffId);

    [Fact]
    public async Task Staff_can_read_but_only_managers_and_owners_can_write()
    {
        var type = await CreateTypeAsync(null);
        var record = await CreateRecordAsync(type, "2030-01-01");

        foreach (var path in new[] { "/api/v1/admin/maintenance/types", "/api/v1/admin/maintenance/records", "/api/v1/admin/maintenance/alerts", $"/api/v1/admin/maintenance/car/{TestData.FiatId}" })
        {
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, path, Staff)).StatusCode);
        }

        foreach (var (method, path) in new[]
        {
            (HttpMethod.Post, "/api/v1/admin/maintenance/types"),
            (HttpMethod.Put, $"/api/v1/admin/maintenance/types/{type}"),
            (HttpMethod.Post, "/api/v1/admin/maintenance/records"),
            (HttpMethod.Put, $"/api/v1/admin/maintenance/records/{record}"),
            (HttpMethod.Put, $"/api/v1/admin/maintenance/records/{record}/complete"),
        })
        {
            var response = await SendAsync(method, path, Staff, "{}");
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Equal("Manager access required", await ErrorAsync(response));
        }
    }

    [Fact]
    public async Task A_type_is_created_and_changed()
    {
        var created = await SendAsync(HttpMethod.Post, "/api/v1/admin/maintenance/types", Owner, """{"name":"Brakes","interval_days":365,"interval_km":0}""");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var type = (await ReadAsync(created)).GetProperty("type");
        Assert.Equal(365, type.GetProperty("interval_days").GetInt32());
        Assert.Equal(JsonValueKind.Null, type.GetProperty("interval_km").ValueKind);

        var changed = (await ReadAsync(await SendAsync(HttpMethod.Put, $"/api/v1/admin/maintenance/types/{type.GetProperty("id").GetString()}", Owner,
            """{"interval_days":null,"description":"Pads and discs"}"""))).GetProperty("type");
        Assert.Equal(JsonValueKind.Null, changed.GetProperty("interval_days").ValueKind);
        Assert.Equal("Pads and discs", changed.GetProperty("description").GetString());

        var missing = await SendAsync(HttpMethod.Put, $"/api/v1/admin/maintenance/types/{Guid.NewGuid()}", Owner, """{"name":7}""");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("Maintenance type not found", await ErrorAsync(missing));
    }

    [Fact]
    public async Task Unknown_cars_and_types_are_400s_and_unknown_records_404s()
    {
        var type = await CreateTypeAsync(null);
        var record = await CreateRecordAsync(type, "2030-02-01");

        foreach (var (body, message) in new[]
        {
            ($$"""{"car_id":"no-such-car","maintenance_type_id":"{{type}}","scheduled_date":"2030-02-01"}""", "Car not found"),
            ($$"""{"car_id":"{{TestData.FiatId}}","maintenance_type_id":"no-such-type","scheduled_date":"2030-02-01"}""", "Maintenance type not found"),
        })
        {
            var response = await SendAsync(HttpMethod.Post, "/api/v1/admin/maintenance/records", Owner, body);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(message, await ErrorAsync(response));
        }

        var badChange = await SendAsync(HttpMethod.Put, $"/api/v1/admin/maintenance/records/{record}", Owner, """{"maintenance_type_id":"no-such-type"}""");
        Assert.Equal(HttpStatusCode.BadRequest, badChange.StatusCode);
        Assert.Equal("Maintenance type not found", await ErrorAsync(badChange));

        foreach (var path in new[] { $"/api/v1/admin/maintenance/records/{Guid.NewGuid()}", $"/api/v1/admin/maintenance/records/{Guid.NewGuid()}/complete" })
        {
            var response = await SendAsync(HttpMethod.Put, path, Owner, """{"cost":"free"}""");
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal("Record not found", await ErrorAsync(response));
        }
    }

    [Fact]
    public async Task Marking_a_record_completed_sets_its_next_due_date_from_the_type()
    {
        var withInterval = await CreateTypeAsync(90);
        var withoutInterval = await CreateTypeAsync(null);
        var first = await CreateRecordAsync(withInterval, "2030-03-01");
        var second = await CreateRecordAsync(withoutInterval, "2030-03-01");

        var completed = (await ReadAsync(await SendAsync(HttpMethod.Put, $"/api/v1/admin/maintenance/records/{first}", Owner, """{"status":"completed","cost":null}""")))
            .GetProperty("record");
        Assert.Equal("completed", completed.GetProperty("status").GetString());
        Assert.NotEqual(JsonValueKind.Null, completed.GetProperty("completed_date").ValueKind);
        var nextDue = DateOnly.FromDateTime(completed.GetProperty("next_due_date").GetDateTime());
        Assert.InRange(nextDue.DayNumber - DateOnly.FromDateTime(DateTime.UtcNow).DayNumber, 89, 91);

        var noInterval = (await ReadAsync(await SendAsync(HttpMethod.Put, $"/api/v1/admin/maintenance/records/{second}", Owner, """{"status":"completed"}""")))
            .GetProperty("record");
        Assert.Equal(JsonValueKind.Null, noInterval.GetProperty("next_due_date").ValueKind);
    }

    [Fact]
    public async Task Completing_records_the_cost_as_one_repair_expense_even_when_raced()
    {
        var type = await CreateTypeAsync(30);
        var record = await CreateRecordAsync(type, "2030-04-01");

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ =>
            SendAsync(HttpMethod.Put, $"/api/v1/admin/maintenance/records/{record}/complete", Owner, """{"cost":"80.25","mileage_at_service":40000}""")));

        var saved = Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
        var completed = (await ReadAsync(saved)).GetProperty("record");
        Assert.Equal(80.25m, completed.GetProperty("cost").GetDecimal());
        Assert.Equal(40000, completed.GetProperty("mileage_at_service").GetInt32());
        foreach (var refused in responses.Where(r => r != saved))
        {
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Equal("Record is already completed", await ErrorAsync(refused));
        }

        await using var db = await api.OpenDatabaseAsync();
        var expense = Assert.Single(await db.QueryAsync<(string Category, decimal Amount, string CarId, string CreatedBy)>(
            "SELECT category, amount, car_id, created_by FROM car_expenses WHERE description = @description",
            new { description = $"Maintenance: {type}" }));
        Assert.Equal(("repair", 80.25m, TestData.FiatId, TestData.OwnerId), expense);
    }

    [Fact]
    public async Task Alerts_split_upcoming_and_overdue_and_lists_page()
    {
        var type = await CreateTypeAsync(null);
        var upcoming = await CreateRecordAsync(type, "2030-05-01", nextDueInDays: 10);
        var overdue = await CreateRecordAsync(type, "2030-05-02", nextDueInDays: -3);
        var done = await CreateRecordAsync(type, "2030-05-03", nextDueInDays: -3, status: "completed");

        var alerts = await ReadAsync(await SendAsync(HttpMethod.Get, "/api/v1/admin/maintenance/alerts", Staff));
        var upcomingIds = Ids(alerts.GetProperty("upcoming"));
        var overdueIds = Ids(alerts.GetProperty("overdue"));
        Assert.Contains(upcoming, upcomingIds);
        Assert.DoesNotContain(upcoming, overdueIds);
        Assert.Contains(overdue, overdueIds);
        Assert.DoesNotContain(done, upcomingIds.Concat(overdueIds));

        var page = await ReadAsync(await SendAsync(HttpMethod.Get, $"/api/v1/admin/maintenance/car/{TestData.FiatId}?limit=100", Staff));
        var mine = page.GetProperty("records").EnumerateArray().Where(r => r.GetProperty("maintenance_type_id").GetString() == type).ToList();
        Assert.Equal([done, overdue, upcoming], mine.Select(r => r.GetProperty("id").GetString()));
        Assert.Equal("Fiat", mine[0].GetProperty("car_brand").GetString());

        var completed = await ReadAsync(await SendAsync(HttpMethod.Get, $"/api/v1/admin/maintenance/records?car_id={TestData.FiatId}&status=completed&limit=1", Staff));
        Assert.All(completed.GetProperty("records").EnumerateArray(), r => Assert.Equal("completed", r.GetProperty("status").GetString()));
        Assert.Equal(1, completed.GetProperty("pagination").GetProperty("limit").GetInt32());
    }

    private static List<string?> Ids(JsonElement records) => [.. records.EnumerateArray().Select(r => r.GetProperty("id").GetString())];

    private async Task<string> CreateTypeAsync(int? intervalDays)
    {
        var id = Guid.NewGuid().ToString();
        await using var db = await api.OpenDatabaseAsync();
        await db.ExecuteAsync("INSERT INTO maintenance_types (id, tenant_id, name, interval_days) VALUES (@id, (SELECT id FROM tenants ORDER BY created_at, id LIMIT 1), @name, @intervalDays)", new { id, name = $"Test {id[..8]}", intervalDays });
        return id;
    }

    private async Task<string> CreateRecordAsync(string typeId, string scheduledDate, int? nextDueInDays = null, string status = "scheduled")
    {
        var id = Guid.NewGuid().ToString();
        await using var db = await api.OpenDatabaseAsync();
        await db.ExecuteAsync(
            """
            INSERT INTO maintenance_records (id, tenant_id, car_id, maintenance_type_id, status, scheduled_date, next_due_date)
            VALUES (@id, (SELECT id FROM tenants ORDER BY created_at, id LIMIT 1), @car, @typeId, @status, @scheduledDate,
                    CASE WHEN @nextDueInDays IS NULL THEN NULL ELSE DATE_ADD(CURDATE(), INTERVAL @nextDueInDays DAY) END)
            """,
            new { id, car = TestData.FiatId, typeId, status, scheduledDate, nextDueInDays });
        return id;
    }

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

        return await Client.SendAsync(request, Cancel);
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>(Cancel);

    private static async Task<string?> ErrorAsync(HttpResponseMessage response) =>
        (await ReadAsync(response)).GetProperty("error").GetString();
}
