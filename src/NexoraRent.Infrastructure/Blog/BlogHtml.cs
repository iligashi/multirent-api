using Ganss.Xss;
using NexoraRent.Core.Blog;

namespace NexoraRent.Infrastructure.Blog;

/// <summary>
/// The HTML a blog post may keep. Post content is shown as HTML on the company's storefront, the
/// same origin as its admin panel and sign-in routes, and the roles that write posts (content
/// editor, marketing) are not trusted with scripts: one could renew a viewer's session and send
/// the token away. Only formatting survives; scripts, event handlers, <c>javascript:</c> links,
/// frames, forms and styles are removed before a post is stored.
/// </summary>
public static class BlogHtml
{
    private static readonly HtmlSanitizer Sanitizer = Create();

    public static string Sanitize(string html) => Sanitizer.Sanitize(html);

    // Posts are also cleaned when read, so a post stored before sanitizing began is never served as
    // it was written; the result is the same for a post that was already clean.
    public static BlogPost Clean(BlogPost post) => post with { Content = Sanitize(post.Content) };

    public static BlogPostRow Clean(BlogPostRow post) => post with { Content = Sanitize(post.Content) };

    private static HtmlSanitizer Create()
    {
        var options = new HtmlSanitizerOptions
        {
            AllowedTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "p", "br", "hr", "h1", "h2", "h3", "h4", "h5", "h6", "strong", "b", "em", "i", "u", "s",
                "blockquote", "pre", "code", "ul", "ol", "li", "a", "img", "figure", "figcaption",
                "table", "thead", "tbody", "tr", "th", "td", "span", "div",
            },
            AllowedAttributes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "href", "title", "src", "alt", "width", "height", "colspan", "rowspan",
            },
            AllowedSchemes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "http", "https", "mailto" },
            UriAttributes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "href", "src" },
        };

        var sanitizer = new HtmlSanitizer(options);

        // Links that leave the site open without handing it window.opener.
        sanitizer.PostProcessNode += (_, e) =>
        {
            if (e.Node is AngleSharp.Dom.IElement { LocalName: "a" } link && link.HasAttribute("href"))
            {
                link.SetAttribute("rel", "noopener noreferrer nofollow");
            }
        };
        return sanitizer;
    }
}
