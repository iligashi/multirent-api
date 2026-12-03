using Dapper;
using MySqlConnector;
using NexoraRent.Core.Blog;
using NexoraRent.Infrastructure.Data;

namespace NexoraRent.Infrastructure.Blog;

/// <summary>The blog routes of <c>server/src/routes/admin.routes.js</c>.</summary>
public sealed class AdminBlogRepository(MySqlConnectionFactory connections) : IAdminBlogRepository
{
    public async Task<IReadOnlyList<BlogPost>> ListAsync(string tenantId, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        var posts = await connection.QueryAsync<BlogPost>(new CommandDefinition(
            """
            SELECT bp.*, CONCAT(u.first_name, ' ', u.last_name) AS author_name
            FROM blog_posts bp LEFT JOIN users u ON u.id = bp.author_id
            WHERE bp.tenant_id = @tenantId
            ORDER BY bp.created_at DESC, bp.id
            """,
            new { tenantId },
            cancellationToken: cancellationToken));
        return [.. posts.Select(BlogHtml.Clean)];
    }

    public async Task<BlogWrite> CreateAsync(string tenantId, NewBlogPost post, string authorId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(post);
        var id = Guid.NewGuid().ToString();

        await using var connection = await connections.OpenAsync(cancellationToken);
        try
        {
            await connection.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO blog_posts (id, tenant_id, title, slug, content, excerpt, cover_image, author_id, is_published, published_at)
                VALUES (@id, @tenantId, @Title, @Slug, @Content, @Excerpt, @CoverImage, @authorId, @IsPublished, IF(@IsPublished, NOW(), NULL))
                """,
                new { id, tenantId, post.Title, post.Slug, Content = BlogHtml.Sanitize(post.Content), post.Excerpt, post.CoverImage, authorId, post.IsPublished },
                cancellationToken: cancellationToken));
        }
        catch (MySqlException exception) when (exception.ErrorCode == MySqlErrorCode.DuplicateKeyEntry)
        {
            return new BlogWrite(BlogWriteStatus.DuplicateSlug);
        }

        return new BlogWrite(BlogWriteStatus.Saved, await GetRowAsync(connection, tenantId, id, cancellationToken));
    }

    public async Task<BlogWrite> UpdateAsync(string tenantId, string id, BlogPostChanges changes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(changes);
        await using var connection = await connections.OpenAsync(cancellationToken);

        // Each value is NULL when not sent, and COALESCE keeps the column, as in Express.
        await connection.ExecuteAsync(new CommandDefinition(
            """
            UPDATE blog_posts SET title = COALESCE(@title, title), content = COALESCE(@content, content),
              excerpt = COALESCE(@excerpt, excerpt), cover_image = COALESCE(@coverImage, cover_image),
              is_published = COALESCE(@isPublished, is_published),
              published_at = CASE WHEN @isPublished = true AND published_at IS NULL THEN NOW() ELSE published_at END
            WHERE tenant_id = @tenantId AND id = @id
            """,
            new
            {
                tenantId,
                id,
                title = Value(changes.Title),
                content = Value(changes.Content) is { } content ? BlogHtml.Sanitize(content) : null,
                excerpt = Value(changes.Excerpt),
                coverImage = Value(changes.CoverImage),
                isPublished = changes.IsPublished.IsSet ? changes.IsPublished.Value : (bool?)null,
            },
            cancellationToken: cancellationToken));

        return await GetRowAsync(connection, tenantId, id, cancellationToken) is { } post
            ? new BlogWrite(BlogWriteStatus.Saved, post)
            : new BlogWrite(BlogWriteStatus.NotFound);
    }

    public async Task<bool> ExistsAsync(string tenantId, string id, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        return await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM blog_posts WHERE tenant_id = @tenantId AND id = @id", new { tenantId, id }, cancellationToken: cancellationToken)) > 0;
    }

    public async Task<bool> DeleteAsync(string tenantId, string id, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        return await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM blog_posts WHERE tenant_id = @tenantId AND id = @id", new { tenantId, id }, cancellationToken: cancellationToken)) > 0;
    }

    private static string? Value(Core.FieldChange<string> change) => change.IsSet ? change.Value : null;

    private static async Task<BlogPostRow?> GetRowAsync(MySqlConnection connection, string tenantId, string id, CancellationToken cancellationToken) =>
        await connection.QuerySingleOrDefaultAsync<BlogPostRow>(new CommandDefinition(
            "SELECT * FROM blog_posts WHERE tenant_id = @tenantId AND id = @id", new { tenantId, id }, cancellationToken: cancellationToken)) is { } post
            ? BlogHtml.Clean(post)
            : null;
}
