using System.Globalization;
using System.Text.Json;
using Dapper;

namespace NexoraRent.ParityTests;

/// <summary>
/// Compares <c>/admin/blog</c> on Express and .NET. Each API makes its own draft (titles start
/// with <c>Parity made</c>; the slug is unique, so the titles differ) and both are removed afterwards.
/// </summary>
[Collection(ParityEnvironment.SharedDatabase)]
public class AdminBlogParityTests
{
    private const string MadePrefix = "Parity made";

    /// <summary>Each API writes its own row and stamps its own publish time.</summary>
    private static readonly HashSet<string> WrittenKeys = new(StringComparer.Ordinal)
    {
        "id", "title", "slug", "created_at", "updated_at", "published_at",
    };

    [Fact]
    public async Task Access_rules_match()
    {
        var customer = await AdminParity.TokenForRoleAsync("customer");
        var staff = await AdminParity.TokenForRoleAsync("staff");

        await AdminParity.AssertSameAsync(HttpMethod.Get, "/api/v1/admin/blog", null, token: null);
        await AdminParity.AssertSameAsync(HttpMethod.Get, "/api/v1/admin/blog", null, customer);
        await AdminParity.AssertSameAsync(HttpMethod.Post, "/api/v1/admin/blog", "{}", staff);
        await AdminParity.AssertSameAsync(HttpMethod.Delete, $"/api/v1/admin/blog/{Guid.NewGuid()}", null, staff);
    }

    [Fact]
    public async Task The_list_matches()
    {
        var staff = await AdminParity.TokenForRoleAsync("staff");

        await AdminParity.AssertSameAsync(HttpMethod.Get, "/api/v1/admin/blog", null, staff);
    }

    [Fact]
    public async Task Posts_are_created_changed_and_deleted_alike()
    {
        var owner = await AdminParity.TokenForRoleAsync("owner");
        var run = Guid.NewGuid().ToString("N")[..8];
        try
        {
            var express = await CreateAsync(ParityEnvironment.ExpressUrl!, $"{MadePrefix} express {run}", owner);
            var dotnet = await CreateAsync(ParityEnvironment.DotnetUrl!, $"{MadePrefix} dotnet {run}", owner);
            AssertSame("POST /admin/blog", express, dotnet);
            var (expressId, dotnetId) = (Id(express), Id(dotnet));

            foreach (var body in new[]
            {
                """{"title":null,"content":"<p>Changed</p>","excerpt":"Short","cover_image":"https://img.example.test/cover.jpg"}""",
                """{"excerpt":"","cover_image":"","is_published":true}""",
                """{"is_published":false}""",
                "{}",
            })
            {
                await AssertPairAsync(HttpMethod.Put, "/api/v1/admin/blog/{0}", expressId, dotnetId, body, owner);
            }

            // Once published, both keep a publish date when the post is unpublished again.
            Assert.Equal(2, await CountWithPublishDateAsync(run));

            await AssertPairAsync(HttpMethod.Delete, "/api/v1/admin/blog/{0}", expressId, dotnetId, null, owner);
            await AssertPairAsync(HttpMethod.Delete, "/api/v1/admin/blog/{0}", expressId, dotnetId, null, owner);
            await AdminParity.AssertSameAsync(HttpMethod.Put, $"/api/v1/admin/blog/{Guid.NewGuid()}", "{}", owner);
        }
        finally
        {
            await CleanUpAsync();
        }
    }

    private static Task<(int Status, JsonElement Body)> CreateAsync(Uri api, string title, string token) =>
        AdminParity.SendAsync(api, HttpMethod.Post, "/api/v1/admin/blog",
            $$"""{"title":"{{title}}","content":"<p>Parity body</p>","excerpt":"","cover_image":"","is_published":false}""", token);

    private static async Task AssertPairAsync(HttpMethod method, string pathFormat, string expressId, string dotnetId, string? body, string token)
    {
        var express = await AdminParity.SendAsync(ParityEnvironment.ExpressUrl!, method, string.Format(CultureInfo.InvariantCulture, pathFormat, expressId), body, token);
        var dotnet = await AdminParity.SendAsync(ParityEnvironment.DotnetUrl!, method, string.Format(CultureInfo.InvariantCulture, pathFormat, dotnetId), body, token);
        AssertSame($"{method} {pathFormat} {body}", express, dotnet);
    }

    private static void AssertSame(string label, (int Status, JsonElement Body) express, (int Status, JsonElement Body) dotnet)
    {
        Assert.True(express.Status == dotnet.Status, $"{label}: {express.Status} vs {dotnet.Status}{Environment.NewLine}{express.Body}{Environment.NewLine}{dotnet.Body}");
        var differences = JsonParity.Compare(express.Body, dotnet.Body, ignoredKeys: WrittenKeys);
        Assert.True(differences.Count == 0, $"{label}: {string.Join("; ", differences)}");
    }

    private static string Id((int Status, JsonElement Body) response)
    {
        Assert.True(response.Status == 201, $"create: {response.Status} {response.Body}");
        return response.Body.GetProperty("post").GetProperty("id").GetString()!;
    }

    private static async Task<int> CountWithPublishDateAsync(string run)
    {
        await using var db = await ParityEnvironment.OpenDatabaseAsync();
        return await db.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM blog_posts WHERE title LIKE @run AND published_at IS NOT NULL", new { run = $"{MadePrefix}%{run}" });
    }

    private static async Task CleanUpAsync()
    {
        await using var db = await ParityEnvironment.OpenDatabaseAsync();
        await db.ExecuteAsync("DELETE FROM blog_posts WHERE title LIKE @prefix", new { prefix = MadePrefix + "%" });
    }
}
