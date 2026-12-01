using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using NetVips;

namespace NexoraRent.IntegrationTests;

/// <summary>
/// <c>POST /upload</c> and <c>POST /admin/cars/:id/images</c>, with images made by libvips and
/// stored in the fixture's local uploads folder. Car uploads go to a car this class adds (and hides).
/// </summary>
[Collection(FleetTests.Name)]
public class UploadApiTests(ApiFixture api)
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private HttpClient Client => api.CreateClient();

    private static string Owner => TestData.AccessToken(TestData.OwnerId);

    private static string Staff => TestData.AccessToken(TestData.StaffId);

    [Fact]
    public async Task An_upload_is_stored_as_webp_and_served_from_uploads()
    {
        var response = await PostAsync("/api/v1/upload", Owner, ("image", Png(2400, 1200), "image/png"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var url = (await ReadAsync(response)).GetProperty("url").GetString()!;
        Assert.Matches("^/uploads/[0-9a-f-]{36}\\.webp$", url);

        var file = await Client.GetAsync(new Uri(url, UriKind.Relative), Cancel);
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        Assert.Equal("image/webp", file.Content.Headers.ContentType?.MediaType);
        Assert.Equal("nosniff", file.Headers.GetValues("X-Content-Type-Options").Single());
        using var image = Image.NewFromBuffer(await file.Content.ReadAsByteArrayAsync(Cancel));
        Assert.Equal((1600, 800), (image.Width, image.Height));

        await using var db = await api.OpenDatabaseAsync();
        Assert.True(await db.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM admin_audit_log WHERE action = 'post /api/v1/upload' AND status_code = 200 AND user_id = @owner", new { owner = TestData.OwnerId }) > 0);
    }

    [Fact]
    public async Task Uploads_are_refused_like_multer_and_sharp_refuse_them()
    {
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync("/api/v1/upload", Staff, ("image", Png(10, 10), "image/png"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync("/api/v1/upload", null, ("image", Png(10, 10), "image/png"))).StatusCode);

        foreach (var (parts, status, message) in new (List<(string, byte[], string)>, HttpStatusCode, string)[]
        {
            ([], HttpStatusCode.BadRequest, "No file uploaded"),
            ([("image", "GIF89a"u8.ToArray(), "image/gif")], HttpStatusCode.BadRequest, "Only JPEG, PNG, WebP, and AVIF images are allowed"),
            ([("image", "not an image"u8.ToArray(), "image/png")], HttpStatusCode.BadRequest, "Uploaded file is not a valid supported image"),
            ([("photo", Png(10, 10), "image/png")], HttpStatusCode.BadRequest, "Unexpected file field"),
            ([("image", Png(10, 10), "image/png"), ("image", Png(10, 10), "image/png")], HttpStatusCode.BadRequest, "Unexpected file field"),
            ([("image", new byte[(3 * 1024 * 1024) + 1], "image/png")], HttpStatusCode.RequestEntityTooLarge, "File too large"),
        })
        {
            var response = await PostAsync("/api/v1/upload", Owner, [.. parts]);
            Assert.Equal(status, response.StatusCode);
            Assert.Equal(message, (await ReadAsync(response)).GetProperty("error").GetString());
        }

        // A multipart body with no parts at all is malformed (a 500 on Express).
        using var empty = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/v1/upload", UriKind.Relative)) { Content = new MultipartFormDataContent() };
        empty.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Owner);
        Assert.Equal(HttpStatusCode.BadRequest, (await Client.SendAsync(empty, Cancel)).StatusCode);

        // A JSON body has no files, as multer skips it.
        using var json = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/v1/upload", UriKind.Relative)) { Content = JsonContent.Create(new { url = "x" }) };
        json.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Owner);
        Assert.Equal(HttpStatusCode.BadRequest, (await Client.SendAsync(json, Cancel)).StatusCode);
    }

    [Fact]
    public async Task Car_images_are_added_after_the_gallery_and_the_first_one_is_primary()
    {
        var car = await CreateCarAsync();
        try
        {
            var path = $"/api/v1/admin/cars/{car}/images";
            Assert.Equal(HttpStatusCode.NotFound, (await PostAsync($"/api/v1/admin/cars/{Guid.NewGuid()}/images", Owner, ("images", Png(10, 10), "image/png"))).StatusCode);
            var none = await PostAsync(path, Owner);
            Assert.Equal("No images uploaded", (await ReadAsync(none)).GetProperty("error").GetString());

            var first = await PostAsync(path, Owner, ("images", Png(100, 100), "image/png"), ("images", Png(200, 100), "image/png"));
            Assert.Equal(HttpStatusCode.Created, first.StatusCode);
            var images = (await ReadAsync(first)).GetProperty("images").EnumerateArray().ToList();
            Assert.Equal([(0, true), (1, false)], images.Select(i => (i.GetProperty("sort_order").GetInt32(), i.GetProperty("is_primary").GetBoolean())));
            Assert.All(images, i => Assert.Equal(car, i.GetProperty("car_id").GetString()));

            var more = (await ReadAsync(await PostAsync(path, Owner, ("images", Png(10, 10), "image/png"))))
                .GetProperty("images").EnumerateArray().Single();
            Assert.Equal((2, false), (more.GetProperty("sort_order").GetInt32(), more.GetProperty("is_primary").GetBoolean()));

            var four = await PostAsync(path, Owner, [.. Enumerable.Repeat(("images", Png(10, 10), "image/png"), 4)]);
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, four.StatusCode);
            Assert.Equal("Too many files", (await ReadAsync(four)).GetProperty("error").GetString());

            // One bad file refuses the request and stores nothing.
            var before = Directory.GetFiles(ApiFixture.UploadsDirectory).Length;
            var mixed = await PostAsync(path, Owner, ("images", Png(10, 10), "image/png"), ("images", "broken"u8.ToArray(), "image/jpeg"));
            Assert.Equal(HttpStatusCode.BadRequest, mixed.StatusCode);
            Assert.Equal(before, Directory.GetFiles(ApiFixture.UploadsDirectory).Length);

            await using var db = await api.OpenDatabaseAsync();
            Assert.Equal(3, await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM car_images WHERE car_id = @car", new { car }));
        }
        finally
        {
            await using var db = await api.OpenDatabaseAsync();
            await db.ExecuteAsync("UPDATE cars SET is_available = false WHERE id = @car", new { car });
        }
    }

    private async Task<string> CreateCarAsync()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/v1/admin/cars", UriKind.Relative))
        {
            Content = JsonContent.Create(new
            {
                brand = "Testmobil", model = $"Uploads {Guid.NewGuid():N}"[..20], year = 2025,
                category = "van", fuel = "diesel", transmission = "manual", price_per_day = 40,
            }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Owner);
        var response = await Client.SendAsync(request, Cancel);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await ReadAsync(response)).GetProperty("car").GetProperty("id").GetString()!;
    }

    private async Task<HttpResponseMessage> PostAsync(string path, string? token, params (string Field, byte[] Bytes, string Type)[] files)
    {
        using var form = new MultipartFormDataContent();
        if (files.Length == 0)
        {
            form.Add(new StringContent("hello"), "note"); // a form with a text field and no file
        }

        foreach (var (field, bytes, type) in files)
        {
            var part = new ByteArrayContent(bytes);
            part.Headers.ContentType = new MediaTypeHeaderValue(type);
            form.Add(part, field, "photo");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(path, UriKind.Relative)) { Content = form };
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return await Client.SendAsync(request, Cancel);
    }

    internal static byte[] Png(int width, int height)
    {
        using var image = Image.Black(width, height).Linear([1], [90]).Cast(Enums.BandFormat.Uchar);
        return image.PngsaveBuffer();
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>(Cancel);
}
