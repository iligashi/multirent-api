using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using NexoraRent.Api.Auth;

namespace NexoraRent.IntegrationTests;

/// <summary>
/// The store's public profile (ADR 25): each store shows its own company's details from its
/// public settings, never another company's and never a private setting.
/// </summary>
public class StorefrontProfileApiTests(ApiFixture api)
{
    private const string Path = "/api/v1/storefront";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_store_shows_its_own_company_profile_and_no_private_setting()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        await using var db = await api.OpenDatabaseAsync();

        // Without settings the store is named after its brand.
        var bare = await GetAsync(world.Ids.Host);
        Assert.Equal(HttpStatusCode.OK, bare.Status);
        Assert.Equal(world.Ids.Marker, bare.Body.GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, bare.Body.GetProperty("contact").GetProperty("phone").ValueKind);

        await db.ExecuteAsync(
            """
            INSERT INTO settings (tenant_id, `key`, value) VALUES
              (@Tenant, 'company_name', '"Peja Wheels"'),
              (@Tenant, 'company_phone', '"+383 49 111 222"'),
              (@Tenant, 'company_email', '"hello@peja.example"'),
              (@Tenant, 'company_city', '"Peja"'),
              (@Tenant, 'working_hours_weekday', '"07:00 - 19:00"'),
              (@Tenant, 'storefront_tagline', '"Into the Rugova mountains"'),
              (@Tenant, 'instagram', '"javascript:alert(1)"'),
              (@Tenant, 'turnaround_minutes', '45'),
              (@Tenant, 'internal_note', '"private-marker-setting"')
            """,
            new { world.Ids.Tenant });

        var profile = await GetAsync(world.Ids.Host);
        Assert.Equal(HttpStatusCode.OK, profile.Status);
        Assert.Equal("Peja Wheels", profile.Body.GetProperty("name").GetString());
        Assert.Equal("Into the Rugova mountains", profile.Body.GetProperty("tagline").GetString());
        Assert.Equal("+383 49 111 222", profile.Body.GetProperty("contact").GetProperty("phone").GetString());
        Assert.Equal("hello@peja.example", profile.Body.GetProperty("contact").GetProperty("email").GetString());
        Assert.Equal("Peja", profile.Body.GetProperty("contact").GetProperty("city").GetString());
        Assert.Equal("07:00 - 19:00", profile.Body.GetProperty("hours").GetProperty("weekday").GetString());
        Assert.Equal(JsonValueKind.Null, profile.Body.GetProperty("social").GetProperty("instagram").ValueKind);

        var raw = profile.Body.GetRawText();
        Assert.DoesNotContain("private-marker-setting", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("turnaround", raw, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unknown_store_host_has_no_profile()
    {
        var unknown = await GetAsync($"nobody-{Guid.NewGuid():N}.nexorarent.com");
        Assert.Equal(HttpStatusCode.NotFound, unknown.Status);
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> GetAsync(string? host)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(Path, UriKind.Relative));
        request.Headers.Add(StorefrontEdge.HostHeader, host);
        request.Headers.Add(StorefrontEdge.KeyHeader, ApiFixture.StorefrontEdgeKey);
        using var response = await api.CreateClient().SendAsync(request, Cancel);
        return (response.StatusCode, await response.Content.ReadFromJsonAsync<JsonElement>(Cancel));
    }
}
