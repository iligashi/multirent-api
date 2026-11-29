using System.Net.Http.Headers;
using System.Text.Json;
using Dapper;
using NetVips;

namespace NexoraRent.ParityTests;

/// <summary>
/// Compares <c>POST /upload</c> and <c>POST /admin/cars/:id/images</c> on Express and .NET. Both
/// store files in the same local folder (run .NET with <c>UPLOADS_DIR</c> set to Express's
/// <c>server/uploads</c>). Express rate-limits uploads to 30 an hour, so the requests here are few.
/// </summary>
[Collection(ParityEnvironment.SharedDatabase)]
public class UploadParityTests
{
    private const string MadeBrand = "Parity made";

    private static readonly HttpClient Http = new(new HttpClientHandler { UseCookies = false }) { Timeout = TimeSpan.FromSeconds(60) };

    /// <summary>Each API makes its own rows and files.</summary>
    private static readonly HashSet<string> WrittenKeys = new(StringComparer.Ordinal) { "id", "car_id", "url", "created_at" };

    /// <summary>
    /// A text field and no file. A form with no parts at all is a 500 on Express (busboy's
    /// "Malformed part header") and a 400 on .NET, so it is not compared.
    /// </summary>
    private static readonly (string Field, byte[] Bytes, string Type) NoteField = ("note", "hello"u8.ToArray(), "");

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Refusals_match()
    {
        var owner = await AdminParity.TokenForRoleAsync("owner");
        var staff = await AdminParity.TokenForRoleAsync("staff");

        await AssertSameAsync("/api/v1/upload", staff, ("image", Png(10, 10), "image/png"));
        await AssertSameAsync("/api/v1/upload", null, ("image", Png(10, 10), "image/png"));
        await AssertSameAsync("/api/v1/upload", owner, NoteField);
        await AssertSameAsync("/api/v1/upload", owner, ("image", "GIF89a"u8.ToArray(), "image/gif"));
        await AssertSameAsync("/api/v1/upload", owner, ("image", "not an image"u8.ToArray(), "image/png"));
        await AssertSameAsync("/api/v1/upload", owner, ("photo", Png(10, 10), "image/png"));
        await AssertSameAsync("/api/v1/upload", owner, ("image", new byte[(3 * 1024 * 1024) + 1], "image/png"));
        await AssertSameAsync($"/api/v1/admin/cars/{Guid.NewGuid()}/images", owner, ("images", Png(10, 10), "image/png"));
    }

    [Fact]
    public async Task An_upload_gives_the_same_webp()
    {
        var owner = await AdminParity.TokenForRoleAsync("owner");
        var file = Png(2400, 1200);

        var express = await PostAsync(ParityEnvironment.ExpressUrl!, "/api/v1/upload", owner, ("image", file, "image/png"));
        var dotnet = await PostAsync(ParityEnvironment.DotnetUrl!, "/api/v1/upload", owner, ("image", file, "image/png"));
        AssertSame("POST /upload", express, dotnet);

        // The files differ in bytes (libvips versions), not in what they show.
        var expressImage = await FetchAsync(ParityEnvironment.ExpressUrl!, express.Body.GetProperty("url").GetString()!);
        var dotnetImage = await FetchAsync(ParityEnvironment.DotnetUrl!, dotnet.Body.GetProperty("url").GetString()!);
        Assert.Equal(expressImage, dotnetImage);
        Assert.Equal(("webpload_buffer", 1600, 800), dotnetImage);
    }

    [Fact]
    public async Task Car_images_are_added_alike()
    {
        var owner = await AdminParity.TokenForRoleAsync("owner");
        var run = Guid.NewGuid().ToString("N")[..8];
        try
        {
            var expressCar = await CreateCarAsync(ParityEnvironment.ExpressUrl!, $"Express uploads {run}", owner);
            var dotnetCar = await CreateCarAsync(ParityEnvironment.DotnetUrl!, $"Dotnet uploads {run}", owner);

            foreach (var files in new (string, byte[], string)[][]
            {
                [NoteField],
                [("images", Png(300, 200), "image/png"), ("images", Jpeg(200, 300), "image/jpeg")],
                [("images", Png(50, 50), "image/png")],
            })
            {
                var express = await PostAsync(ParityEnvironment.ExpressUrl!, $"/api/v1/admin/cars/{expressCar}/images", owner, files);
                var dotnet = await PostAsync(ParityEnvironment.DotnetUrl!, $"/api/v1/admin/cars/{dotnetCar}/images", owner, files);
                AssertSame($"POST /admin/cars/:id/images ({files.Length} files)", express, dotnet);
            }
        }
        finally
        {
            await using var db = await ParityEnvironment.OpenDatabaseAsync();
            await db.ExecuteAsync("DELETE FROM cars WHERE brand = @brand", new { brand = MadeBrand });
        }
    }

    private static async Task AssertSameAsync(string path, string? token, params (string Field, byte[] Bytes, string Type)[] files)
    {
        var express = await PostAsync(ParityEnvironment.ExpressUrl!, path, token, files);
        var dotnet = await PostAsync(ParityEnvironment.DotnetUrl!, path, token, files);
        AssertSame($"POST {path} {string.Join(", ", files.Select(f => $"{f.Field}:{f.Type}:{f.Bytes.Length}"))}", express, dotnet);
    }

    private static void AssertSame(string label, (int Status, JsonElement Body) express, (int Status, JsonElement Body) dotnet)
    {
        Assert.True(express.Status == dotnet.Status, $"{label}: {express.Status} vs {dotnet.Status}{Environment.NewLine}{express.Body}{Environment.NewLine}{dotnet.Body}");
        var differences = JsonParity.Compare(express.Body, dotnet.Body, ignoredKeys: WrittenKeys);
        Assert.True(differences.Count == 0, $"{label}: {string.Join("; ", differences)}");
    }

    private static async Task<(int Status, JsonElement Body)> PostAsync(Uri api, string path, string? token, params (string Field, byte[] Bytes, string Type)[] files)
    {
        ParityEnvironment.SkipUnlessWritesConfigured();
        using var form = new MultipartFormDataContent();
        foreach (var (field, bytes, type) in files)
        {
            var part = new ByteArrayContent(bytes);
            if (type.Length == 0)
            {
                form.Add(part, field); // a text field
                continue;
            }

            part.Headers.ContentType = new MediaTypeHeaderValue(type);
            form.Add(part, field, "photo");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(api, path)) { Content = form };
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        using var response = await Http.SendAsync(request, Cancel);
        var text = await response.Content.ReadAsStringAsync(Cancel);
        return ((int)response.StatusCode, JsonDocument.Parse(text).RootElement.Clone());
    }

    private static async Task<(string Loader, int Width, int Height)> FetchAsync(Uri api, string url)
    {
        var bytes = await Http.GetByteArrayAsync(new Uri(api, url), Cancel);
        using var image = Image.NewFromBuffer(bytes);
        return ((string)image.Get("vips-loader"), image.Width, image.Height);
    }

    private static async Task<string> CreateCarAsync(Uri api, string model, string token)
    {
        var (status, body) = await AdminParity.SendAsync(api, HttpMethod.Post, "/api/v1/admin/cars", $$"""
            {"brand":"{{MadeBrand}}","model":"{{model}}","year":2025,"category":"van","fuel":"diesel","transmission":"manual","price_per_day":40}
            """, token);
        Assert.True(status == 201, $"create car: {status} {body}");
        return body.GetProperty("car").GetProperty("id").GetString()!;
    }

    private static byte[] Png(int width, int height)
    {
        using var image = Image.Black(width, height).Linear([1], [90]).Cast(Enums.BandFormat.Uchar);
        return image.PngsaveBuffer();
    }

    private static byte[] Jpeg(int width, int height)
    {
        using var image = Image.Black(width, height).Linear([1], [150]).Cast(Enums.BandFormat.Uchar);
        return image.JpegsaveBuffer();
    }
}
