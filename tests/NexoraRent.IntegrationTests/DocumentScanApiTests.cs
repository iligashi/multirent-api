using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NetVips;
using NexoraRent.Api;

namespace NexoraRent.IntegrationTests;

/// <summary>
/// Driver document scans (ADR 15), on a company of each test's own, so turning scans on never
/// touches the shared seed company. Files land in the fixture's private documents folder.
/// </summary>
public class DocumentScanApiTests(ApiFixture api)
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Uploads_wait_for_the_company_to_turn_scans_on()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        var refused = await UploadAsync(world, "licence_front", Png(400, 250));
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("Document scans are turned off for this company", await ErrorAsync(refused));

        var badSetting = await SendAsync(world, HttpMethod.Put, "/api/v1/admin/settings", """{"document_scans_enabled":"yes"}""");
        Assert.Equal(HttpStatusCode.BadRequest, badSetting.StatusCode);
        Assert.Equal("document_scans_enabled must be true or false", await ErrorAsync(badSetting));

        await EnableAsync(world);
        Assert.Equal(HttpStatusCode.Created, (await UploadAsync(world, "licence_front", Png(400, 250))).StatusCode);
    }

    [Fact]
    public async Task A_scan_is_re_encoded_kept_privately_served_without_caching_and_audited()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        await EnableAsync(world);

        var created = await UploadAsync(world, "passport", Png(3600, 1200));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var scan = (await ReadAsync(created)).GetProperty("scan");
        var id = scan.GetProperty("id").GetString()!;
        Assert.Equal("passport", scan.GetProperty("kind").GetString());

        // Stored under ids only, as WebP, scaled to fit 2400 px.
        var file = Path.Combine(ApiFixture.DocumentsDirectory, "tenants", world.Ids.Tenant, "scans", id);
        Assert.True(File.Exists(file));
        Assert.Equal(scan.GetProperty("byte_size").GetInt64(), new FileInfo(file).Length);

        var list = await ReadAsync(await SendAsync(world, HttpMethod.Get, ScansPath(world)));
        Assert.True(list.GetProperty("enabled").GetBoolean());
        Assert.Contains(id, list.GetProperty("scans").EnumerateArray().Select(s => s.GetProperty("id").GetString()));

        var served = await SendAsync(world, HttpMethod.Get, $"{ScansPath(world)}/{id}/file");
        Assert.Equal(HttpStatusCode.OK, served.StatusCode);
        Assert.Equal("image/webp", served.Content.Headers.ContentType!.MediaType);
        Assert.True(served.Headers.CacheControl!.NoStore);
        using (var image = Image.NewFromBuffer(await served.Content.ReadAsByteArrayAsync(Cancel)))
        {
            Assert.Equal((2400, 800), (image.Width, image.Height));
            Assert.StartsWith("webpload", (string)image.Get("vips-loader"), StringComparison.Ordinal);
        }

        await using var db = await api.OpenDatabaseAsync();
        Assert.Equal(1, await db.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM admin_audit_log WHERE tenant_id = @tenant AND method = 'GET' AND path = @path",
            new { tenant = world.Ids.Tenant, path = $"{ScansPath(world)}/{id}/file" }));
    }

    [Theory]
    [InlineData("selfie", "image/png", HttpStatusCode.BadRequest, "kind must be one of: id_back, id_front, licence_back, licence_front, passport")]
    [InlineData("passport", "image/gif", HttpStatusCode.BadRequest, "Only JPEG, PNG, WebP, and AVIF images are allowed")]
    public async Task Bad_uploads_are_refused(string kind, string type, HttpStatusCode status, string message)
    {
        await using var world = await TenantWorld.CreateAsync(api);
        await EnableAsync(world);

        var response = await UploadAsync(world, kind, Png(10, 10), type);
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(message, await ErrorAsync(response));

        var noFile = await UploadAsync(world, "passport", null);
        Assert.Equal(HttpStatusCode.BadRequest, noFile.StatusCode);
        Assert.Equal("A scan needs one image in the file field", await ErrorAsync(noFile));

        var notImage = await UploadAsync(world, "passport", "not an image"u8.ToArray());
        Assert.Equal(HttpStatusCode.BadRequest, notImage.StatusCode);
        Assert.Empty(Directory.Exists(TenantFolder(world)) ? Directory.GetFiles(TenantFolder(world), "*", SearchOption.AllDirectories) : []);
    }

    [Fact]
    public async Task A_driver_has_at_most_ten_scans()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        await EnableAsync(world);
        // The test company's driver already has one scan (TenantWorld), so nine more reach ten.
        for (var i = 0; i < 9; i++)
        {
            Assert.Equal(HttpStatusCode.Created, (await UploadAsync(world, "id_front", Png(20, 20))).StatusCode);
        }

        var eleventh = await UploadAsync(world, "id_front", Png(20, 20));
        Assert.Equal(HttpStatusCode.Conflict, eleventh.StatusCode);
        Assert.Equal("A driver can have at most 10 scans", await ErrorAsync(eleventh));
        Assert.Equal(9, Directory.GetFiles(TenantFolder(world), "*", SearchOption.AllDirectories).Length);
    }

    [Fact]
    public async Task Deleting_a_scan_or_its_driver_removes_the_file_too()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        await EnableAsync(world);
        var first = await UploadedIdAsync(world);
        var second = await UploadedIdAsync(world);

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(world, HttpMethod.Delete, $"{ScansPath(world)}/{first}")).StatusCode);
        Assert.False(File.Exists(ScanFile(world, first)));
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(world, HttpMethod.Get, $"{ScansPath(world)}/{first}/file")).StatusCode);

        var removed = await SendAsync(world, HttpMethod.Delete, $"/api/v1/admin/reservations/{world.Ids.CompletedReservation}/drivers/{world.Ids.Driver}");
        Assert.Equal(HttpStatusCode.OK, removed.StatusCode);
        Assert.False(File.Exists(ScanFile(world, second)));
    }

    [Fact]
    public async Task Retention_removes_scans_ninety_days_after_the_rental_closed_unless_held()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        await EnableAsync(world);
        var scan = await UploadedIdAsync(world);

        await using var db = await api.OpenDatabaseAsync();
        await db.ExecuteAsync("""
            UPDATE reservations SET pickup_date = UTC_TIMESTAMP() - INTERVAL 92 DAY, dropoff_date = UTC_TIMESTAMP() - INTERVAL 91 DAY,
              updated_at = UTC_TIMESTAMP() - INTERVAL 91 DAY
            WHERE tenant_id = @Tenant AND id = @CompletedReservation
            """, new { world.Ids.Tenant, world.Ids.CompletedReservation });

        await db.ExecuteAsync("UPDATE rental_drivers SET retention_hold = TRUE WHERE tenant_id = @Tenant AND id = @Driver", new { world.Ids.Tenant, world.Ids.Driver });
        await RetentionAsync();
        Assert.True(File.Exists(ScanFile(world, scan)));

        await db.ExecuteAsync("UPDATE rental_drivers SET retention_hold = FALSE WHERE tenant_id = @Tenant AND id = @Driver", new { world.Ids.Tenant, world.Ids.Driver });
        await RetentionAsync();
        Assert.False(File.Exists(ScanFile(world, scan)));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM driver_document_scans WHERE tenant_id = @Tenant AND id = @scan", new { world.Ids.Tenant, scan }));
    }

    private Task RetentionAsync() =>
        api.Services.GetServices<IHostedService>().OfType<DriverDocumentRetention>().Single().RunOnceAsync(Cancel);

    private static string ScansPath(TenantWorld world) =>
        $"/api/v1/admin/reservations/{world.Ids.CompletedReservation}/drivers/{world.Ids.Driver}/scans";

    private static string TenantFolder(TenantWorld world) => Path.Combine(ApiFixture.DocumentsDirectory, "tenants", world.Ids.Tenant);

    private static string ScanFile(TenantWorld world, string id) => Path.Combine(TenantFolder(world), "scans", id);

    private async Task EnableAsync(TenantWorld world) =>
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(world, HttpMethod.Put, "/api/v1/admin/settings", """{"document_scans_enabled":true}""")).StatusCode);

    private async Task<string> UploadedIdAsync(TenantWorld world)
    {
        var response = await UploadAsync(world, "licence_front", Png(40, 25));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await ReadAsync(response)).GetProperty("scan").GetProperty("id").GetString()!;
    }

    private async Task<HttpResponseMessage> UploadAsync(TenantWorld world, string kind, byte[]? file, string type = "image/png")
    {
        using var form = new MultipartFormDataContent { { new StringContent(kind), "kind" } };
        if (file is not null)
        {
            var part = new ByteArrayContent(file);
            part.Headers.ContentType = new MediaTypeHeaderValue(type);
            form.Add(part, "file", "licence.png");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(ScansPath(world), UriKind.Relative)) { Content = form };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", TestData.AccessToken(world.Ids.Owner));
        return await api.CreateClient().SendAsync(request, Cancel);
    }

    private async Task<HttpResponseMessage> SendAsync(TenantWorld world, HttpMethod method, string path, string? json = null)
    {
        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", TestData.AccessToken(world.Ids.Owner));
        if (json is not null)
        {
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        return await api.CreateClient().SendAsync(request, Cancel);
    }

    private static byte[] Png(int width, int height) => UploadApiTests.Png(width, height);

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>(Cancel);

    private static async Task<string?> ErrorAsync(HttpResponseMessage response) =>
        (await ReadAsync(response)).GetProperty("error").GetString();
}
