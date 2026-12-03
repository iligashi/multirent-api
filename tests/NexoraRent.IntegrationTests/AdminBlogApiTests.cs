using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Dapper;

namespace NexoraRent.IntegrationTests;

/// <summary><c>/admin/blog</c>. Each test makes its own posts, with a unique title.</summary>
public class AdminBlogApiTests(ApiFixture api)
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private HttpClient Client => api.CreateClient();

    private static string Owner => TestData.AccessToken(TestData.OwnerId);

    private static string Staff => TestData.AccessToken(TestData.StaffId);

    [Fact]
    public async Task Staff_can_list_posts_but_only_managers_and_owners_can_write()
    {
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, "/api/v1/admin/blog", Staff)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Get, "/api/v1/admin/blog", null)).StatusCode);

        foreach (var (method, path) in new[]
        {
            (HttpMethod.Post, "/api/v1/admin/blog"),
            (HttpMethod.Put, $"/api/v1/admin/blog/{Guid.NewGuid()}"),
            (HttpMethod.Delete, $"/api/v1/admin/blog/{Guid.NewGuid()}"),
        })
        {
            var response = await SendAsync(method, path, Staff, "{}");
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Equal("Manager access required", await ErrorAsync(response));
        }
    }

    [Fact]
    public async Task A_draft_is_created_listed_published_and_deleted()
    {
        var title = $"Draft {Guid.NewGuid():N}";
        var created = await SendAsync(HttpMethod.Post, "/api/v1/admin/blog", Owner,
            $$"""{"title":"{{title}}","content":"<p>Body</p>","excerpt":"","cover_image":"","is_published":false}""");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var post = (await ReadAsync(created)).GetProperty("post");
        var id = post.GetProperty("id").GetString()!;
        Assert.Equal(title.ToLowerInvariant().Replace(' ', '-'), post.GetProperty("slug").GetString());
        Assert.Equal(TestData.OwnerId, post.GetProperty("author_id").GetString());
        Assert.Equal(JsonValueKind.Null, post.GetProperty("excerpt").ValueKind);
        Assert.Equal(JsonValueKind.Null, post.GetProperty("published_at").ValueKind);
        Assert.False(post.TryGetProperty("author_name", out _));

        var listed = (await ReadAsync(await SendAsync(HttpMethod.Get, "/api/v1/admin/blog", Owner))).GetProperty("posts")
            .EnumerateArray().Single(p => p.GetProperty("id").GetString() == id);
        Assert.False(string.IsNullOrEmpty(listed.GetProperty("author_name").GetString()));

        var published = (await ReadAsync(await SendAsync(HttpMethod.Put, $"/api/v1/admin/blog/{id}", Owner,
            """{"title":null,"excerpt":"Short","cover_image":"https://img.example.test/cover.jpg","is_published":true}"""))).GetProperty("post");
        Assert.Equal(title, published.GetProperty("title").GetString());
        Assert.Equal("Short", published.GetProperty("excerpt").GetString());
        Assert.True(published.GetProperty("is_published").GetBoolean());
        var publishedAt = published.GetProperty("published_at").GetString();
        Assert.NotNull(publishedAt);

        // An empty cover keeps the cover; publishing again keeps the first publish date.
        var again = (await ReadAsync(await SendAsync(HttpMethod.Put, $"/api/v1/admin/blog/{id}", Owner,
            """{"cover_image":"","excerpt":"","is_published":true}"""))).GetProperty("post");
        Assert.Equal("https://img.example.test/cover.jpg", again.GetProperty("cover_image").GetString());
        Assert.Equal("", again.GetProperty("excerpt").GetString());
        Assert.Equal(publishedAt, again.GetProperty("published_at").GetString());

        var deleted = await SendAsync(HttpMethod.Delete, $"/api/v1/admin/blog/{id}", Owner);
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        Assert.Equal("Post deleted", (await ReadAsync(deleted)).GetProperty("message").GetString());
        await using var db = await api.OpenDatabaseAsync();
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM blog_posts WHERE id = @id", new { id }));
    }

    [Fact]
    public async Task A_post_stored_before_sanitizing_is_served_clean()
    {
        var id = Guid.NewGuid().ToString();
        await using var db = await api.OpenDatabaseAsync();
        await db.ExecuteAsync(
            "INSERT INTO blog_posts (id, tenant_id, title, slug, content, author_id, is_published, published_at) "
            + "VALUES (@id, @tenantId, 'Legacy', @slug, @content, @author, true, NOW())",
            new { id, tenantId = TestData.TenantId, slug = $"legacy-{id[..8]}", content = "<p>Old</p><img src=x onerror=\"alert(1)\">", author = TestData.OwnerId });
        try
        {
            var listed = (await ReadAsync(await SendAsync(HttpMethod.Get, "/api/v1/admin/blog", Owner))).GetProperty("posts")
                .EnumerateArray().Single(p => p.GetProperty("id").GetString() == id);
            var content = listed.GetProperty("content").GetString()!;
            Assert.Contains("<p>Old</p>", content, StringComparison.Ordinal);
            Assert.DoesNotContain("onerror", content, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await db.ExecuteAsync("DELETE FROM blog_posts WHERE id = @id", new { id });
        }
    }

    [Fact]
    public async Task Post_content_keeps_its_formatting_but_loses_scripts_on_create_and_on_edit()
    {
        var title = $"Script {Guid.NewGuid():N}";
        var payload = "<p>Hi</p><img src=x onerror=\"fetch('/api/v1/auth/staff/refresh')\"><script>alert(1)</script>";
        var created = await SendAsync(HttpMethod.Post, "/api/v1/admin/blog", Owner,
            JsonSerializer.Serialize(new { title, content = payload, is_published = true }));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var post = (await ReadAsync(created)).GetProperty("post");
        var id = post.GetProperty("id").GetString()!;
        try
        {
            var stored = post.GetProperty("content").GetString()!;
            Assert.Contains("<p>Hi</p>", stored, StringComparison.Ordinal);
            Assert.DoesNotContain("onerror", stored, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("<script", stored, StringComparison.OrdinalIgnoreCase);

            var edited = (await ReadAsync(await SendAsync(HttpMethod.Put, $"/api/v1/admin/blog/{id}", Owner,
                JsonSerializer.Serialize(new { content = "<a href=\"javascript:alert(1)\">x</a><b>kept</b>" })))).GetProperty("post");
            var content = edited.GetProperty("content").GetString()!;
            Assert.DoesNotContain("javascript:", content, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("<b>kept</b>", content, StringComparison.Ordinal);
        }
        finally
        {
            await SendAsync(HttpMethod.Delete, $"/api/v1/admin/blog/{id}", Owner);
        }
    }

    [Fact]
    public async Task Bad_bodies_are_400s_missing_posts_404s_and_a_taken_slug_409()
    {
        var bad = await SendAsync(HttpMethod.Post, "/api/v1/admin/blog", Owner, """{"title":"No content"}""");
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.StartsWith("content must be text", await ErrorAsync(bad), StringComparison.Ordinal);

        foreach (var (method, body) in new[] { (HttpMethod.Put, """{"title":""}"""), (HttpMethod.Put, "{}"), (HttpMethod.Delete, (string?)null) })
        {
            var missing = await SendAsync(method, $"/api/v1/admin/blog/{Guid.NewGuid()}", Owner, body);
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            Assert.Equal("Post not found", await ErrorAsync(missing));
        }

        var title = $"Taken {Guid.NewGuid():N}";
        var body2 = $$"""{"title":"{{title}}","content":"x"}""";
        var id = (await ReadAsync(await SendAsync(HttpMethod.Post, "/api/v1/admin/blog", Owner, body2))).GetProperty("post").GetProperty("id").GetString();
        var taken = await SendAsync(HttpMethod.Post, "/api/v1/admin/blog", Owner, $$"""{"title":"{{title}}!","content":"y"}""");
        Assert.Equal(HttpStatusCode.Conflict, taken.StatusCode);
        Assert.Equal("A post with this title already exists", await ErrorAsync(taken));

        var invalid = await SendAsync(HttpMethod.Put, $"/api/v1/admin/blog/{id}", Owner, """{"is_published":"yes"}""");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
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
