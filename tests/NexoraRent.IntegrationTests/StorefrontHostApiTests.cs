using System.Net;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Configuration;
using MySqlConnector;
using NexoraRent.Api.Auth;

namespace NexoraRent.IntegrationTests;

/// <summary>
/// Storefront requests resolved by host (docs/adr/0005-tenant-resolution.md): the host counts
/// only with the edge key, must be a verified domain of an open tenant and brand, and, until
/// customers have per-tenant accounts, must belong to the initial tenant.
/// </summary>
public class StorefrontHostApiTests(ApiFixture api)
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_verified_domain_of_the_store_serves_its_catalogue_in_any_case_and_with_a_port()
    {
        await using var db = await api.OpenDatabaseAsync();
        var host = await AddDomainAsync(db, await DataTenantAsync(db), verified: true);
        try
        {
            var response = await GetCarsAsync($"{host.ToUpperInvariant()}:3000", ApiFixture.StorefrontEdgeKey);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(JsonDocument.Parse(await response.Content.ReadAsStringAsync(Cancel)).RootElement.GetProperty("total").GetInt32() > 0);
        }
        finally
        {
            await db.ExecuteAsync("DELETE FROM tenant_domains WHERE host = @host", new { host });
        }
    }

    [Fact]
    public async Task Without_the_edge_key_the_host_is_not_believed()
    {
        await using var db = await api.OpenDatabaseAsync();
        var host = await AddDomainAsync(db, await DataTenantAsync(db), verified: true);
        try
        {
            foreach (var key in new string?[] { null, "", "integration-edge-key-that-is-long-enough-24681" })
            {
                var response = await GetCarsAsync(host, key);
                Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
                Assert.Equal("Store not found", await ErrorAsync(response));
            }
        }
        finally
        {
            await db.ExecuteAsync("DELETE FROM tenant_domains WHERE host = @host", new { host });
        }
    }

    [Fact]
    public async Task An_unknown_unverified_or_malformed_host_is_not_found()
    {
        await using var db = await api.OpenDatabaseAsync();
        var unverified = await AddDomainAsync(db, await DataTenantAsync(db), verified: false);
        try
        {
            foreach (var host in new[] { unverified, $"unknown-{Guid.NewGuid():N}.test", "bad host", "shop.test/evil" })
            {
                var response = await GetCarsAsync(host, ApiFixture.StorefrontEdgeKey);
                Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
                Assert.Equal("Store not found", await ErrorAsync(response));
            }
        }
        finally
        {
            await db.ExecuteAsync("DELETE FROM tenant_domains WHERE host = @host", new { host = unverified });
        }
    }

    [Fact]
    public async Task Another_tenants_store_shows_only_its_own_cars_and_a_closed_one_is_not_found()
    {
        await using var db = await api.OpenDatabaseAsync();
        var other = await CreateTenantAsync(db);
        try
        {
            var host = await AddDomainAsync(db, other, verified: true);

            // Open since the contract step: its catalogue, which has none of the first tenant's cars.
            var open = await GetCarsAsync(host, ApiFixture.StorefrontEdgeKey);
            Assert.Equal(HttpStatusCode.OK, open.StatusCode);
            Assert.Empty(JsonDocument.Parse(await open.Content.ReadAsStringAsync(Cancel)).RootElement.GetProperty("cars").EnumerateArray());

            await db.ExecuteAsync("UPDATE tenants SET status = 'suspended' WHERE id = @other", new { other });
            var suspended = await GetCarsAsync(host, ApiFixture.StorefrontEdgeKey);
            Assert.Equal("Store not found", await ErrorAsync(suspended));

            await db.ExecuteAsync("""
                UPDATE tenants SET status = 'active' WHERE id = @other;
                UPDATE brands SET status = 'inactive' WHERE tenant_id = @other;
                """, new { other });
            var inactiveBrand = await GetCarsAsync(host, ApiFixture.StorefrontEdgeKey);
            Assert.Equal("Store not found", await ErrorAsync(inactiveBrand));
        }
        finally
        {
            await DeleteTenantAsync(db, other);
        }
    }

    [Fact]
    public async Task Signing_up_in_or_renewing_a_session_follows_the_same_host_rules()
    {
        await using var db = await api.OpenDatabaseAsync();
        var other = await CreateTenantAsync(db);
        try
        {
            var host = await AddDomainAsync(db, other, verified: true);
            foreach (var path in new[] { "/api/v1/auth/register", "/api/v1/auth/login", "/api/v1/auth/refresh" })
            {
                var forged = await PostAsync(path, host, "integration-edge-key-that-is-long-enough-00000");
                Assert.Equal(HttpStatusCode.NotFound, forged.StatusCode);
                Assert.Equal("Store not found", await ErrorAsync(forged));
            }
        }
        finally
        {
            await DeleteTenantAsync(db, other);
        }
    }

    [Fact]
    public async Task A_customer_of_one_store_is_a_stranger_in_another()
    {
        await using var db = await api.OpenDatabaseAsync();
        var other = await CreateTenantAsync(db);
        var email = $"two-stores-{Guid.NewGuid():N}@example.test";
        const string password = "long-enough-password";
        try
        {
            var host = await AddDomainAsync(db, other, verified: true);
            var body = JsonSerializer.Serialize(new { email, password, first_name = "Two", last_name = "Stores" });

            var registered = await PostAsync("/api/v1/auth/register", host, ApiFixture.StorefrontEdgeKey, body);
            Assert.Equal(HttpStatusCode.Created, registered.StatusCode);
            var token = JsonDocument.Parse(await registered.Content.ReadAsStringAsync(Cancel)).RootElement.GetProperty("accessToken").GetString()!;
            Assert.Equal(other, await db.ExecuteScalarAsync<string>("SELECT tenant_id FROM customer_accounts WHERE email = @email", new { email }));

            // The first tenant's store (no host) knows neither the login nor the token.
            using var login = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/login")
            {
                Content = new StringContent(JsonSerializer.Serialize(new { email, password }), System.Text.Encoding.UTF8, "application/json"),
            };
            Assert.Equal(HttpStatusCode.Unauthorized, (await api.CreateClient().SendAsync(login, Cancel)).StatusCode);

            using var bookings = new HttpRequestMessage(HttpMethod.Get, "/api/v1/reservations/mine");
            bookings.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            var foreign = await api.CreateClient().SendAsync(bookings, Cancel);
            Assert.Equal(HttpStatusCode.Unauthorized, foreign.StatusCode);
            Assert.Equal("Invalid token", await ErrorAsync(foreign));

            // A second account with the same email is a different customer, of the first tenant.
            using var again = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/register")
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
            };
            Assert.Equal(HttpStatusCode.Created, (await api.CreateClient().SendAsync(again, Cancel)).StatusCode);
            Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT COUNT(DISTINCT tenant_id) FROM customer_accounts WHERE email = @email", new { email }));
        }
        finally
        {
            await db.ExecuteAsync("DELETE FROM customer_accounts WHERE email = @email", new { email });
            await DeleteTenantAsync(db, other);
        }
    }

    [Fact]
    public async Task Without_a_host_the_store_is_the_initial_tenants_as_before()
    {
        var response = await GetCarsAsync(host: null, key: null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public void The_edge_key_must_be_strong_and_requiring_a_host_needs_one()
    {
        Assert.Throws<InvalidOperationException>(() => Load(("STOREFRONT_EDGE_KEY", "short")));
        Assert.Throws<InvalidOperationException>(() => Load(("STOREFRONT_EDGE_KEY", "change-me-change-me-change-me-change-me")));
        Assert.Throws<InvalidOperationException>(() => Load(("STOREFRONT_REQUIRE_HOST", "true")));
        Assert.Throws<InvalidOperationException>(() => Load(("STOREFRONT_REQUIRE_HOST", "yes")));

        var edge = Load(("STOREFRONT_EDGE_KEY", ApiFixture.StorefrontEdgeKey), ("STOREFRONT_REQUIRE_HOST", "true"));
        Assert.True(edge.RequireHost);
        Assert.True(edge.Trusts(ApiFixture.StorefrontEdgeKey));
        Assert.False(edge.Trusts(ApiFixture.StorefrontEdgeKey + "x"));
        Assert.False(edge.Trusts(null));

        var keyless = Load();
        Assert.False(keyless.RequireHost);
        Assert.False(keyless.Trusts(""));
    }

    private static StorefrontEdge Load(params (string Key, string Value)[] settings) =>
        StorefrontEdge.Load(new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value)))
            .Build());

    private async Task<HttpResponseMessage> GetCarsAsync(string? host, string? key)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/cars");
        if (host is not null)
        {
            request.Headers.TryAddWithoutValidation(StorefrontEdge.HostHeader, host);
        }

        if (key is not null)
        {
            request.Headers.TryAddWithoutValidation(StorefrontEdge.KeyHeader, key);
        }

        return await api.CreateClient().SendAsync(request, Cancel);
    }

    /// <summary>A POST as the edge sends it from a browser on the store: with Origin, an empty JSON body.</summary>
    private async Task<HttpResponseMessage> PostAsync(string path, string host, string key, string json = "{}")
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("Origin", ApiFixture.ClientOrigin);
        request.Headers.TryAddWithoutValidation(StorefrontEdge.HostHeader, host);
        request.Headers.TryAddWithoutValidation(StorefrontEdge.KeyHeader, key);
        return await api.CreateClient().SendAsync(request, Cancel);
    }

    private static async Task<string?> ErrorAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync(Cancel)).RootElement.GetProperty("error").GetString();

    private static Task<string> DataTenantAsync(MySqlConnection db) =>
        db.ExecuteScalarAsync<string>("SELECT id FROM tenants ORDER BY created_at, id LIMIT 1")!;

    /// <summary>A domain of the tenant's first brand, with a host of its own; returns the host.</summary>
    private static async Task<string> AddDomainAsync(MySqlConnection db, string tenantId, bool verified)
    {
        var host = $"store-{Guid.NewGuid():N}.test";
        await db.ExecuteAsync("""
            INSERT INTO tenant_domains (id, tenant_id, brand_id, host, kind, verified_at)
            SELECT UUID(), @tenantId, b.id, @host, 'platform_subdomain', IF(@verified, NOW(), NULL)
            FROM brands b WHERE b.tenant_id = @tenantId ORDER BY b.created_at, b.id LIMIT 1
            """, new { tenantId, host, verified });
        return host;
    }

    private static async Task DeleteTenantAsync(MySqlConnection db, string id) =>
        await db.ExecuteAsync("""
            DELETE FROM tenant_domains WHERE tenant_id = @id;
            DELETE FROM brands WHERE tenant_id = @id;
            DELETE FROM legal_entities WHERE tenant_id = @id;
            DELETE FROM tenants WHERE id = @id;
            """, new { id });

    /// <summary>An active second tenant with a legal entity and a brand, created "later" than the initial one.</summary>
    private static async Task<string> CreateTenantAsync(MySqlConnection db)
    {
        var id = Guid.NewGuid().ToString();
        var legalEntity = Guid.NewGuid().ToString();
        await db.ExecuteAsync("""
            INSERT INTO tenants (id, slug, name, status, created_at) VALUES (@id, @slug, 'Host test', 'active', CURRENT_TIMESTAMP + INTERVAL 1 DAY);
            INSERT INTO legal_entities (id, tenant_id, legal_name) VALUES (@legalEntity, @id, 'Host test');
            INSERT INTO brands (id, tenant_id, legal_entity_id, slug, name) VALUES (UUID(), @id, @legalEntity, @slug, 'Host test');
            """, new { id, legalEntity, slug = $"host-{id[..8]}" });
        return id;
    }
}
