using System.Text.Json;
using NexoraRent.Core.Blog;

namespace NexoraRent.UnitTests;

public class AdminBlogRequestTests
{
    [Theory]
    [InlineData("Hello, World!", "hello-world")]
    [InlineData("  --Top 10 cars in 2026--  ", "top-10-cars-in-2026")]
    [InlineData("Udhëtim në Kosovë", "udh-tim-n-kosov")]
    [InlineData("Çka ka të re?", "ka-ka-t-re")]
    [InlineData("¿¡!", "")]
    public void The_slug_is_built_as_express_builds_it(string title, string slug) =>
        Assert.Equal(slug, BlogSlug.From(title));

    [Fact]
    public void A_post_from_the_admin_form_treats_empty_optional_fields_as_none()
    {
        var (post, error) = AdminBlogRequest.ReadNew(Parse("""{"title":"Road trip","content":"<p>Go</p>","excerpt":"","cover_image":"","is_published":false}"""));

        Assert.Null(error);
        Assert.Equal(new NewBlogPost("Road trip", "<p>Go</p>", null, null, false), post);
        Assert.Equal("road-trip", post!.Slug);
    }

    [Theory]
    [InlineData("""{"content":"x"}""", "title must be text")]
    [InlineData("""{"title":"T"}""", "content must be text")]
    [InlineData("""{"title":"T","content":"x","cover_image":"javascript:alert(1)"}""", "cover_image must be an http(s) URL")]
    [InlineData("""{"title":"T","content":"x","is_published":"yes"}""", "is_published must be true or false")]
    [InlineData("""{"title":"!!!","content":"x"}""", AdminBlogRequest.NoSlugMessage)]
    public void Bad_posts_are_rejected(string body, string message)
    {
        var (post, error) = AdminBlogRequest.ReadNew(Parse(body));

        Assert.Null(post);
        Assert.StartsWith(message, error, StringComparison.Ordinal);
    }

    [Fact]
    public void Changes_keep_null_fields_and_an_empty_cover_but_store_an_empty_excerpt()
    {
        var (changes, error) = AdminBlogRequest.ReadChanges(Parse("""{"title":null,"excerpt":"","cover_image":"","is_published":true}"""));

        Assert.Null(error);
        Assert.Equal(new BlogPostChanges { Excerpt = "", IsPublished = true }, changes);
    }

    [Theory]
    [InlineData("""{"title":""}""", "title must be text")]
    [InlineData("""{"cover_image":"//evil.example.com/x.png"}""", "cover_image must be")]
    public void Bad_changes_are_rejected(string body, string message) =>
        Assert.StartsWith(message, AdminBlogRequest.ReadChanges(Parse(body)).Error, StringComparison.Ordinal);

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();
}
