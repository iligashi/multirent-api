using NexoraRent.Api.Auth;
using NexoraRent.Api.Http;
using NexoraRent.Core.Catalog;
using NexoraRent.Core.Tenancy;

namespace NexoraRent.Api.Endpoints;

/// <summary>
/// Branches (ADR 14) and extras, used by the reservation form: in the store, and under
/// <c>/admin</c> for staff, in the company of their <c>X-Tenant-Id</c>. Staff with
/// <c>settings.manage</c> add and change branches.
/// </summary>
internal static class CatalogEndpoints
{
    private const string BranchNotFound = "Branch not found";
    private const string DuplicateBranchName = "This company already has a branch with that name";

    public static RouteGroupBuilder MapCatalogEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/branches", async (RequestTenant tenant, ICatalogRepository catalog, CancellationToken cancellationToken) =>
                Results.Ok(new { branches = await catalog.ListActiveBranchesAsync(tenant.Id, tenant.BrandId, cancellationToken) }))
            .RequireStorefront()
            .WithTags("Catalog")
            .WithName("ListBranches");

        // The route and key before ADR 14, kept until every client reads /branches.
        api.MapGet("/locations", async (RequestTenant tenant, ICatalogRepository catalog, CancellationToken cancellationToken) =>
                Results.Ok(new { locations = await catalog.ListActiveBranchesAsync(tenant.Id, tenant.BrandId, cancellationToken) }))
            .RequireStorefront()
            .WithTags("Catalog")
            .WithName("ListLocations");

        api.MapGet("/extras", async (RequestTenant tenant, ICatalogRepository catalog, CancellationToken cancellationToken) =>
                Results.Ok(new { extras = await catalog.ListActiveExtrasAsync(tenant.Id, cancellationToken) }))
            .RequireStorefront()
            .WithTags("Catalog")
            .WithName("ListExtras");

        var admin = api.MapGroup("/admin").WithTags("Admin: catalog").RequireStaff();

        // Every branch, closed ones too: the branch list and the booking form (which offers only
        // the open ones) both read it. A scoped member sees only their branches (ADR 18).
        admin.MapGet("/branches", async (HttpContext context, RequestTenant tenant, ICatalogRepository catalog, CancellationToken cancellationToken) =>
                Results.Ok(new { branches = InScope(context, await catalog.ListBranchesAsync(tenant.Id, cancellationToken), branch => branch.Id) }))
            .RequirePermission(Permissions.ReservationsRead)
            .BranchAware()
            .WithName("AdminListBranches");
        admin.MapPost("/branches", CreateBranchAsync)
            .RequirePermission(Permissions.SettingsManage)
            .WithName("AdminCreateBranch");
        admin.MapPut("/branches/{id}", UpdateBranchAsync)
            .RequirePermission(Permissions.SettingsManage)
            .WithName("AdminUpdateBranch");

        // Before ADR 14: the open branches under the old key.
        admin.MapGet("/locations", async (HttpContext context, RequestTenant tenant, ICatalogRepository catalog, CancellationToken cancellationToken) =>
                Results.Ok(new { locations = InScope(context, await catalog.ListActiveBranchesAsync(tenant.Id, brandId: null, cancellationToken), branch => branch.Id) }))
            .RequirePermission(Permissions.ReservationsRead)
            .BranchAware()
            .WithName("AdminListLocations");

        // The company's extras, which every booking form needs, scoped or not.
        admin.MapGet("/extras", async (RequestTenant tenant, ICatalogRepository catalog, CancellationToken cancellationToken) =>
                Results.Ok(new { extras = await catalog.ListActiveExtrasAsync(tenant.Id, cancellationToken) }))
            .RequirePermission(Permissions.ReservationsRead)
            .BranchAware()
            .WithName("AdminListExtras");

        return api;
    }

    /// <summary>The branches a scoped member works in (ADR 18); every branch for everyone else.</summary>
    private static IEnumerable<T> InScope<T>(HttpContext context, IEnumerable<T> branches, Func<T, string> id) =>
        context.Staff().BranchIds is { } scope
            ? branches.Where(branch => scope.Contains(id(branch), StringComparer.OrdinalIgnoreCase))
            : branches;

    private static async Task<IResult> CreateBranchAsync(HttpContext context, RequestTenant tenant, ICatalogRepository catalog, CancellationToken cancellationToken)
    {
        var (body, bodyError) = await JsonBody.ReadObjectAsync(context.Request, cancellationToken);
        if (bodyError is not null)
        {
            return bodyError;
        }

        var (fields, error) = BranchRequest.Read(body, isCreate: true);
        return fields is null
            ? ErrorHandling.Error(StatusCodes.Status400BadRequest, error!)
            : Respond(await catalog.CreateBranchAsync(tenant.Id, fields, cancellationToken), StatusCodes.Status201Created);
    }

    private static async Task<IResult> UpdateBranchAsync(string id, HttpContext context, RequestTenant tenant, ICatalogRepository catalog, CancellationToken cancellationToken)
    {
        var (body, bodyError) = await JsonBody.ReadObjectAsync(context.Request, cancellationToken);
        if (bodyError is not null)
        {
            return bodyError;
        }

        var (fields, error) = BranchRequest.Read(body, isCreate: false);
        return fields is null
            ? ErrorHandling.Error(StatusCodes.Status400BadRequest, error!)
            : Respond(await catalog.UpdateBranchAsync(tenant.Id, id, fields, cancellationToken), StatusCodes.Status200OK);
    }

    private static IResult Respond(BranchWriteResult result, int savedStatus) => result.Status switch
    {
        BranchWriteStatus.Saved => Results.Json(new { branch = result.Branch }, statusCode: savedStatus),
        BranchWriteStatus.NotFound => ErrorHandling.Error(StatusCodes.Status404NotFound, BranchNotFound),
        BranchWriteStatus.DuplicateName => ErrorHandling.Error(StatusCodes.Status409Conflict, DuplicateBranchName),
        _ => throw new InvalidOperationException($"Unknown branch write status {result.Status}"),
    };
}
