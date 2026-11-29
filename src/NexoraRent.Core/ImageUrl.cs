namespace NexoraRent.Core;

/// <summary>
/// Which image URLs the admin may store (car images, blog covers). They end up in an
/// <c>img src</c> on the public site, so only an absolute http(s) URL or a path on this site
/// (such as <c>/uploads/x.webp</c>) is allowed: not <c>javascript:</c>, <c>data:</c> or a
/// protocol-relative <c>//host</c>.
/// </summary>
public static class ImageUrl
{
    public const int MaxLength = 2048;

    /// <summary>The rule, for messages such as <c>"url " + Rule</c>.</summary>
    public const string Rule = "must be an http(s) URL or a path starting with /";

    public static bool IsAllowed(string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (url.Length > MaxLength || url.Any(char.IsWhiteSpace) || url.Any(char.IsControl))
        {
            return false;
        }

        if (url.StartsWith('/'))
        {
            return !url.StartsWith("//", StringComparison.Ordinal) && !url.StartsWith("/\\", StringComparison.Ordinal);
        }

        return Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            && uri.Host.Length > 0;
    }
}
