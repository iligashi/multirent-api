using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace NexoraRent.IntegrationTests;

/// <summary>Access tokens: typed by subject (docs/adr/0004-staff-identity-and-customer-accounts.md).</summary>
public class AuthApiTests(ApiFixture api)
{
    private HttpClient Client => api.CreateClient();

    [Fact]
    public async Task Me_returns_the_customer_account_for_a_customer_token()
    {
        var response = await GetMeAsync(TestData.CustomerToken(TestData.CustomerId));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var user = (await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken)).GetProperty("user");
        Assert.Equal(TestData.CustomerId, user.GetProperty("id").GetString());
        Assert.Equal("customer@example.test", user.GetProperty("email").GetString());
        Assert.Equal("customer", user.GetProperty("role").GetString());
        Assert.False(user.TryGetProperty("password_hash", out _));
        Assert.Equal(["email", "first_name", "id", "last_name", "phone", "role"], user.EnumerateObject().Select(p => p.Name).Order());
    }

    [Fact]
    public async Task Me_returns_the_staff_user_for_a_staff_token()
    {
        var response = await GetMeAsync(TestData.AccessToken(TestData.OwnerId));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var user = (await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken)).GetProperty("user");
        Assert.Equal("owner", user.GetProperty("role").GetString());
    }

    [Fact]
    public async Task A_token_from_before_the_cutover_is_rejected()
    {
        // No typ claim: issued by Express or the previous release, before customers had accounts.
        await AssertUnauthorizedAsync(await GetMeAsync(TestData.UntypedToken(TestData.OwnerId)), "Invalid token");
    }

    [Fact]
    public async Task A_customer_token_finds_no_account_in_another_tenant()
    {
        var token = TestData.CustomerToken(TestData.CustomerId, tenantId: Guid.NewGuid().ToString());
        await AssertUnauthorizedAsync(await GetMeAsync(token), "User not found");
    }

    [Fact]
    public async Task Me_without_token_is_rejected()
    {
        await AssertUnauthorizedAsync(await GetMeAsync(null), "Access token required");
    }

    [Fact]
    public async Task Me_with_expired_token_is_rejected()
    {
        await AssertUnauthorizedAsync(await GetMeAsync(TestData.CustomerToken(TestData.CustomerId, TimeSpan.FromMinutes(-1))), "Token expired");
    }

    [Fact]
    public async Task Me_with_wrong_signature_is_rejected()
    {
        var token = TestData.CustomerToken(TestData.CustomerId, secret: "a-different-secret-that-is-also-long-enough-000");
        await AssertUnauthorizedAsync(await GetMeAsync(token), "Invalid token");
    }

    [Fact]
    public async Task Me_for_deleted_user_is_rejected()
    {
        await AssertUnauthorizedAsync(await GetMeAsync(TestData.AccessToken("99999999-9999-4999-8999-999999999999")), "User not found");
    }

    private async Task<HttpResponseMessage> GetMeAsync(string? token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/api/v1/auth/me", UriKind.Relative));
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return await Client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private static async Task AssertUnauthorizedAsync(HttpResponseMessage response, string expectedError)
    {
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        Assert.Equal(expectedError, body.GetProperty("error").GetString());
    }
}
