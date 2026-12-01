using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Dapper;

namespace NexoraRent.IntegrationTests;

/// <summary>
/// The dashboard, revenue, customer, message and settings routes of <c>/admin</c>, and the public
/// <c>POST /contact</c>. Other tests add bookings in parallel, so figures are checked against
/// the database or within one response rather than as fixed numbers.
/// </summary>
[Collection(FleetTests.Name)]
public class AdminOverviewApiTests(ApiFixture api)
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private HttpClient Client => api.CreateClient();

    private static string Owner => TestData.AccessToken(TestData.OwnerId);

    private static string Staff => TestData.AccessToken(TestData.StaffId);

    private static string Customer => TestData.CustomerToken(TestData.CustomerId);

    [Fact]
    public async Task Customers_cannot_see_the_overview_and_staff_cannot_change_settings()
    {
        foreach (var path in new[] { "/api/v1/admin/dashboard", "/api/v1/admin/revenue", "/api/v1/admin/customers", "/api/v1/admin/messages", "/api/v1/admin/settings" })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Get, path, Customer)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, path, Staff)).StatusCode);
        }

        var refused = await SendAsync(HttpMethod.Put, "/api/v1/admin/settings", Staff, """{"test_staff":1}""");
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal("Manager access required", await ErrorAsync(refused));
    }

    [Fact]
    public async Task The_dashboard_counts_what_the_database_holds()
    {
        var body = await ReadAsync(await SendAsync(HttpMethod.Get, "/api/v1/admin/dashboard", Staff));

        await using var db = await api.OpenDatabaseAsync();
        Assert.Equal(await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM cars WHERE is_available = true AND tenant_id = (SELECT id FROM tenants ORDER BY created_at, id LIMIT 1)"), body.GetProperty("available_cars").GetInt32());
        Assert.True(body.GetProperty("revenue_this_month").GetDecimal() >= 0);
        var statuses = body.GetProperty("status_distribution").EnumerateArray().ToList();
        Assert.Contains(statuses, s => s.GetProperty("status").GetString() == "confirmed" && s.GetProperty("count").GetInt32() >= 1);
        Assert.Equal(statuses.Select(s => s.GetProperty("status").GetString()).Distinct().Count(), statuses.Count);
        Assert.Equal(JsonValueKind.Array, body.GetProperty("revenue_chart").ValueKind);
    }

    [Fact]
    public async Task Revenue_takes_known_periods_and_falls_back_to_a_year()
    {
        foreach (var period in new[] { "7d", "30d", "90d", "12m", "1 DAY) OR (1=1" })
        {
            var response = await SendAsync(HttpMethod.Get, $"/api/v1/admin/revenue?period={Uri.EscapeDataString(period)}", Staff);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await ReadAsync(response);
            Assert.True(body.GetProperty("top_cars").GetArrayLength() <= 10);
            Assert.Equal(JsonValueKind.Array, body.GetProperty("by_category").ValueKind);
        }
    }

    [Fact]
    public async Task Customers_are_listed_with_their_totals_and_only_customers_have_profiles()
    {
        var body = await ReadAsync(await SendAsync(HttpMethod.Get, "/api/v1/admin/customers?search=customer%40example.test", Staff));
        var customer = Assert.Single(body.GetProperty("customers").EnumerateArray());
        Assert.Equal(TestData.CustomerId, customer.GetProperty("id").GetString());
        Assert.True(customer.GetProperty("total_bookings").GetInt32() >= 1);

        var all = await ReadAsync(await SendAsync(HttpMethod.Get, "/api/v1/admin/customers?limit=100", Staff));
        Assert.DoesNotContain(TestData.StaffId, all.GetProperty("customers").EnumerateArray().Select(c => c.GetProperty("id").GetString()));

        var profile = (await ReadAsync(await SendAsync(HttpMethod.Get, $"/api/v1/admin/customers/{TestData.CustomerId}", Staff))).GetProperty("customer");
        Assert.Equal("Arta", profile.GetProperty("first_name").GetString());
        var reservations = profile.GetProperty("reservations").EnumerateArray().ToList();
        Assert.NotEmpty(reservations);
        Assert.All(reservations, r => Assert.Equal(TestData.CustomerId, r.GetProperty("user_id").GetString()));
        Assert.False(string.IsNullOrEmpty(reservations[0].GetProperty("brand").GetString()));

        foreach (var id in new[] { TestData.StaffId, Guid.NewGuid().ToString() })
        {
            var missing = await SendAsync(HttpMethod.Get, $"/api/v1/admin/customers/{id}", Staff);
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            Assert.Equal("Customer not found", await ErrorAsync(missing));
        }
    }

    [Fact]
    public async Task A_contact_message_reaches_the_inbox_and_is_marked_read()
    {
        var sent = await SendAsync(HttpMethod.Post, "/api/v1/contact", token: null,
            """{"name":"Visitor","email":"visitor@example.test","phone":"","subject":"Airport pickup","message":"Do you deliver to the airport?"}""");
        Assert.Equal(HttpStatusCode.Created, sent.StatusCode);
        var sentBody = await ReadAsync(sent);
        Assert.Equal("Message sent successfully", sentBody.GetProperty("message").GetString());
        var id = sentBody.GetProperty("id").GetString()!;

        var inbox = (await ReadAsync(await SendAsync(HttpMethod.Get, "/api/v1/admin/messages", Staff))).GetProperty("messages");
        var message = inbox.EnumerateArray().Single(m => m.GetProperty("id").GetString() == id);
        Assert.Equal(JsonValueKind.Null, message.GetProperty("phone").ValueKind);
        Assert.False(message.GetProperty("is_read").GetBoolean());

        for (var i = 0; i < 2; i++)
        {
            Assert.Equal("Marked as read", (await ReadAsync(await SendAsync(HttpMethod.Put, $"/api/v1/admin/messages/{id}/read", Staff))).GetProperty("message").GetString());
        }

        await using var db = await api.OpenDatabaseAsync();
        Assert.True(await db.ExecuteScalarAsync<bool>("SELECT is_read FROM contact_messages WHERE id = @id", new { id }));

        var missing = await SendAsync(HttpMethod.Put, $"/api/v1/admin/messages/{Guid.NewGuid()}/read", Staff);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task A_bad_contact_message_gets_the_validation_body()
    {
        var response = await SendAsync(HttpMethod.Post, "/api/v1/contact", token: null, """{"name":"Visitor","email":"not-an-email"}""");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await ReadAsync(response);
        Assert.Equal("Validation failed", body.GetProperty("error").GetString());
        Assert.Equal(["email", "message"], body.GetProperty("errors").EnumerateArray().Select(e => e.GetProperty("field").GetString()));
    }

    [Fact]
    public async Task Settings_are_saved_as_json_all_or_nothing()
    {
        var saved = await SendAsync(HttpMethod.Put, "/api/v1/admin/settings", Owner, """{"test_currency":"EUR","test_hours":{"open":8,"close":20.0}}""");
        Assert.Equal("Settings updated", (await ReadAsync(saved)).GetProperty("message").GetString());

        var settings = (await ReadAsync(await SendAsync(HttpMethod.Get, "/api/v1/admin/settings", Staff))).GetProperty("settings");
        Assert.Equal("\"EUR\"", settings.GetProperty("test_currency").GetString());
        Assert.Equal("""{"open":8,"close":20}""", settings.GetProperty("test_hours").GetString());

        var refused = await SendAsync(HttpMethod.Put, "/api/v1/admin/settings", Owner, $$"""{"test_currency":"USD","{{new string('k', 101)}}":1}""");
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        await using var db = await api.OpenDatabaseAsync();
        Assert.Equal("\"EUR\"", await db.QuerySingleAsync<string>("SELECT value FROM settings WHERE `key` = 'test_currency'"));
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
