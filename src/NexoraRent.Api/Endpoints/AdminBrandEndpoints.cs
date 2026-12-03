using NexoraRent.Api.Auth;
using NexoraRent.Api.Http;
using NexoraRent.Core.Catalog;
using NexoraRent.Core.Tenancy;

namespace NexoraRent.Api.Endpoints;

/// <summary>
/// A company's storefront brands and the branches each one offers (ADR 16). Brands themselves are
/// created with the company (ADR 9); here staff only choose their branches.
/// </summary>
internal static class AdminBrandEndpoints
{
    private const string BrandNotFound = "Brand not found";
    private const string BranchNotFound = "branch_ids must all be branches of this company";

    public static RouteGroupBuilder MapAdminBrandEndpoints(this RouteGroupBuilder api)
    {
        var brands = api.MapGroup("/admin/brands").WithTags("Admin: brands").RequireStaff(Permissions.SettingsRead);

        brands.MapGet("/", async (RequestTenant tenant, IBrandBranchRepository repository, CancellationToken cancellationToken) =>
                Results.Ok(new { brands = await repository.ListBrandsAsync(tenant.Id, cancellationToken) }))
            .WithName("AdminListBrands");
        brands.MapPut("/{brandId}/branches", SetBranchesAsync)
            .RequirePermission(Permissions.SettingsManage)
            .WithName("AdminSetBrandBranches");

        return api;
    }

    private static async Task<IResult> SetBranchesAsync(
        string brandId, HttpContext context, RequestTenant tenant, IBrandBranchRepository repository, CancellationToken cancellationToken)
    {
        var (body, bodyError) = await JsonBody.ReadObjectAsync(context.Request, cancellationToken);
        if (bodyError is not null)
        {
            return bodyError;
        }

        var (branchIds, error) = BrandBranchesRequest.Read(body);
        if (branchIds is null)
        {
            return ErrorHandling.Error(StatusCodes.Status400BadRequest, error!);
        }

        var result = await repository.SetBranchesAsync(tenant.Id, brandId, branchIds, cancellationToken);
        return result.Status switch
        {
            BrandBranchesStatus.Saved => Results.Ok(new { brand = result.Brand }),
            BrandBranchesStatus.BrandNotFound => ErrorHandling.Error(StatusCodes.Status404NotFound, BrandNotFound),
            BrandBranchesStatus.BranchNotFound => ErrorHandling.Error(StatusCodes.Status400BadRequest, BranchNotFound),
            _ => throw new InvalidOperationException($"Unknown brand branches status {result.Status}"),
        };
    }
}
