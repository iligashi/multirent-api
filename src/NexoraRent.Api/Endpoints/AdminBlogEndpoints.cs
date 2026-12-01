using NexoraRent.Api.Auth;
using NexoraRent.Api.Http;
using NexoraRent.Core.Blog;
using NexoraRent.Core.Tenancy;

namespace NexoraRent.Api.Endpoints;

/// <summary>
/// Ported from the blog routes of <c>server/src/routes/admin.routes.js</c>. Staff can list every
/// post, drafts too; writing needs a manager or owner.
/// </summary>
internal static class AdminBlogEndpoints
{
    private const string PostNotFound = "Post not found";

    public static RouteGroupBuilder MapAdminBlogEndpoints(this RouteGroupBuilder api)
    {
        var blog = api.MapGroup("/admin/blog").WithTags("Admin: blog").RequireStaff(Permissions.BlogRead);

        blog.MapGet("/", ListAsync).WithName("AdminListBlogPosts");
        blog.MapPost("/", CreateAsync).RequirePermission(Permissions.BlogManage).WithName("AdminCreateBlogPost");
        blog.MapPut("/{id}", UpdateAsync).RequirePermission(Permissions.BlogManage).WithName("AdminUpdateBlogPost");
        blog.MapDelete("/{id}", DeleteAsync).RequirePermission(Permissions.BlogManage).WithName("AdminDeleteBlogPost");

        return api;
    }

    private static async Task<IResult> ListAsync(RequestTenant tenant, IAdminBlogRepository repository, CancellationToken cancellationToken) =>
        Results.Ok(new { posts = await repository.ListAsync(tenant.Id, cancellationToken) });

    private static async Task<IResult> CreateAsync(HttpContext context, RequestTenant tenant, IAdminBlogRepository repository, CancellationToken cancellationToken)
    {
        var (body, bodyError) = await JsonBody.ReadObjectAsync(context.Request, cancellationToken);
        if (bodyError is not null)
        {
            return bodyError;
        }

        var (post, error) = AdminBlogRequest.ReadNew(body);
        return post is null
            ? ErrorHandling.Error(StatusCodes.Status400BadRequest, error!)
            : WriteResult(await repository.CreateAsync(tenant.Id, post, context.CurrentUser()!.Id, cancellationToken), StatusCodes.Status201Created);
    }

    private static async Task<IResult> UpdateAsync(string id, HttpContext context, RequestTenant tenant, IAdminBlogRepository repository, CancellationToken cancellationToken)
    {
        var (body, bodyError) = await JsonBody.ReadObjectAsync(context.Request, cancellationToken);
        if (bodyError is not null)
        {
            return bodyError;
        }

        var (changes, error) = AdminBlogRequest.ReadChanges(body);
        if (changes is null)
        {
            // A missing post is answered first, as Express would (it checks after its UPDATE).
            return await repository.ExistsAsync(tenant.Id, id, cancellationToken)
                ? ErrorHandling.Error(StatusCodes.Status400BadRequest, error!)
                : ErrorHandling.Error(StatusCodes.Status404NotFound, PostNotFound);
        }

        return WriteResult(await repository.UpdateAsync(tenant.Id, id, changes, cancellationToken), StatusCodes.Status200OK);
    }

    private static async Task<IResult> DeleteAsync(string id, RequestTenant tenant, IAdminBlogRepository repository, CancellationToken cancellationToken) =>
        await repository.DeleteAsync(tenant.Id, id, cancellationToken)
            ? Results.Ok(new { message = "Post deleted" })
            : ErrorHandling.Error(StatusCodes.Status404NotFound, PostNotFound);

    private static IResult WriteResult(BlogWrite result, int successStatus) => result.Status switch
    {
        BlogWriteStatus.NotFound => ErrorHandling.Error(StatusCodes.Status404NotFound, PostNotFound),
        BlogWriteStatus.DuplicateSlug => ErrorHandling.Error(StatusCodes.Status409Conflict, "A post with this title already exists"),
        _ => Results.Json(new { post = result.Post }, statusCode: successStatus),
    };
}
