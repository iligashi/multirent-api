using NexoraRent.Infrastructure.Blog;

namespace NexoraRent.UnitTests;

/// <summary>Blog post HTML keeps formatting and loses anything that runs (security review, December 2026).</summary>
public class BlogHtmlTests
{
    [Theory]
    [InlineData("<img src=x onerror=\"fetch('/api/v1/auth/staff/refresh')\">", "onerror")]
    [InlineData("<script>alert(1)</script><p>Hi</p>", "<script")]
    [InlineData("<a href=\"javascript:alert(1)\">click</a>", "javascript:")]
    [InlineData("<a href=\"JaVaScRiPt:alert(1)\">click</a>", "alert")]
    [InlineData("<iframe src=\"https://evil.example\"></iframe>", "<iframe")]
    [InlineData("<svg><script>alert(1)</script></svg>", "<svg")]
    [InlineData("<p style=\"background:url(javascript:alert(1))\">x</p>", "style")]
    [InlineData("<form action=\"https://evil.example\"><input name=p></form>", "<form")]
    [InlineData("<img src=\"data:image/svg+xml;base64,PHN2Zz48L3N2Zz4=\">", "data:")]
    [InlineData("<math><mtext><table><mglyph><style><img src=x onerror=alert(1)>", "onerror")]
    public void Anything_that_runs_is_removed(string html, string removed) =>
        Assert.DoesNotContain(removed, BlogHtml.Sanitize(html), StringComparison.OrdinalIgnoreCase);

    [Fact]
    public void Formatting_links_and_images_are_kept()
    {
        var html = "<h2>Spring offers</h2><p><strong>20%</strong> off <em>all</em> SUVs.</p><ul><li>One</li></ul>"
            + "<p><a href=\"https://example.com/offer\">Details</a></p><img src=\"/uploads/car.webp\" alt=\"Car\">";

        var clean = BlogHtml.Sanitize(html);

        Assert.Contains("<h2>Spring offers</h2>", clean, StringComparison.Ordinal);
        Assert.Contains("<strong>20%</strong>", clean, StringComparison.Ordinal);
        Assert.Contains("<li>One</li>", clean, StringComparison.Ordinal);
        Assert.Contains("href=\"https://example.com/offer\"", clean, StringComparison.Ordinal);
        Assert.Contains("rel=\"noopener noreferrer nofollow\"", clean, StringComparison.Ordinal);
        Assert.Contains("src=\"/uploads/car.webp\"", clean, StringComparison.Ordinal);
    }
}
