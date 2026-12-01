using System.Text;
using System.Text.Json;

namespace NexoraRent.Core.Blog;

public sealed record NewBlogPost(string Title, string Content, string? Excerpt, string? CoverImage, bool IsPublished)
{
    /// <summary>
    /// Express's slug: <c>title.toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/(^-|-$)/g, '')</c>.
    /// </summary>
    public string Slug => BlogSlug.From(Title);
}

/// <summary>
/// The columns <c>PUT /admin/blog/:id</c> changes. Express writes each with
/// <c>COALESCE(value, column)</c>, so a field that is not sent (or is null) keeps its value; the
/// slug never changes.
/// </summary>
public sealed record BlogPostChanges
{
    public FieldChange<string> Title { get; init; }
    public FieldChange<string> Content { get; init; }
    public FieldChange<string> Excerpt { get; init; }
    public FieldChange<string> CoverImage { get; init; }
    public FieldChange<bool> IsPublished { get; init; }
}

public enum BlogWriteStatus
{
    Saved,
    NotFound,
    DuplicateSlug,
}

public sealed record BlogWrite(BlogWriteStatus Status, BlogPostRow? Post = null);

public static class BlogSlug
{
    public static string From(string title)
    {
        ArgumentNullException.ThrowIfNull(title);
        var slug = new StringBuilder(title.Length);
        foreach (var c in title.ToLowerInvariant())
        {
            if (c is (>= 'a' and <= 'z') or (>= '0' and <= '9'))
            {
                slug.Append(c);
            }
            else if (slug.Length > 0 && slug[^1] != '-')
            {
                slug.Append('-');
            }
        }

        return slug.ToString().TrimEnd('-');
    }
}

/// <summary>Reads the bodies of the <c>/admin/blog</c> writes.</summary>
public static class AdminBlogRequest
{
    public const string NoSlugMessage = "title must contain a letter (a-z) or a digit, for the post's URL";

    private const int MaxTitleLength = 300;
    private const int MaxExcerptLength = 500;

    public static (NewBlogPost? Post, string? Error) ReadNew(JsonElement body)
    {
        var reader = new BodyReader(body);
        var title = reader.RequiredText("title", MaxTitleLength);
        var content = reader.RequiredText("content", BodyReader.TextColumnBytes);
        var excerpt = reader.OptionalText("excerpt", MaxExcerptLength);
        var cover = CoverImage(reader, reader.OptionalText("cover_image", ImageUrl.MaxLength));
        var isPublished = Published(reader);

        if (reader.Error is not null)
        {
            return (null, reader.Error);
        }

        var post = new NewBlogPost(title!, content!, excerpt, cover, isPublished);
        return post.Slug.Length == 0 ? (null, NoSlugMessage) : (post, null);
    }

    /// <summary>
    /// Null keeps a field, as <c>COALESCE</c> does. The admin form always sends
    /// <c>excerpt</c> and <c>cover_image</c>: an empty excerpt is stored as sent (Express clears
    /// it that way), an empty cover keeps the cover (Express turns it into null).
    /// </summary>
    public static (BlogPostChanges? Changes, string? Error) ReadChanges(JsonElement body)
    {
        var reader = new BodyReader(body);
        var changes = new BlogPostChanges();
        bool Given(string key) => reader.Has(key, out var value) && value.ValueKind != JsonValueKind.Null;

        if (Given("title")) changes = changes with { Title = reader.RequiredText("title", MaxTitleLength)! };
        if (Given("content")) changes = changes with { Content = reader.RequiredText("content", BodyReader.TextColumnBytes)! };
        if (Given("excerpt")) changes = changes with { Excerpt = reader.NullableText("excerpt", MaxExcerptLength)! };
        if (CoverImage(reader, reader.OptionalText("cover_image", ImageUrl.MaxLength)) is { } cover) changes = changes with { CoverImage = cover };
        if (Given("is_published")) changes = changes with { IsPublished = reader.Flag("is_published") };

        return reader.Error is null ? (changes, null) : (null, reader.Error);
    }

    private static string? CoverImage(BodyReader reader, string? url) =>
        url is not null && !ImageUrl.IsAllowed(url) ? reader.Fail<string>($"cover_image {ImageUrl.Rule}") : url;

    /// <summary><c>is_published || false</c>; only true or false is accepted when it is sent.</summary>
    private static bool Published(BodyReader reader) =>
        !reader.IsBlank("is_published") && reader.Flag("is_published");
}

/// <summary>Mirrors the blog routes of <c>server/src/routes/admin.routes.js</c>.</summary>
public interface IAdminBlogRepository
{
    /// <summary>Every post, drafts too, newest first.</summary>
    Task<IReadOnlyList<BlogPost>> ListAsync(string tenantId, CancellationToken cancellationToken);

    Task<BlogWrite> CreateAsync(string tenantId, NewBlogPost post, string authorId, CancellationToken cancellationToken);

    Task<BlogWrite> UpdateAsync(string tenantId, string id, BlogPostChanges changes, CancellationToken cancellationToken);

    Task<bool> ExistsAsync(string tenantId, string id, CancellationToken cancellationToken);

    Task<bool> DeleteAsync(string tenantId, string id, CancellationToken cancellationToken);
}
