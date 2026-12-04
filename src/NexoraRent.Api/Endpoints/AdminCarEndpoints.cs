using NexoraRent.Api.Auth;
using NexoraRent.Api.Http;
using NexoraRent.Core;
using NexoraRent.Core.Cars;
using NexoraRent.Core.Tenancy;

namespace NexoraRent.Api.Endpoints;

/// <summary>
/// Ported from the car routes of <c>server/src/routes/admin.routes.js</c>. Staff can read a car;
/// every write needs a manager or owner. The multipart image upload is in <see cref="UploadEndpoints"/>.
/// A member limited to some branches (ADR 18) reads and changes only the cars based at them.
/// </summary>
internal static class AdminCarEndpoints
{
    private const string CarNotFound = "Car not found";
    private const string OutsideScope = "home_branch_id must be one of your branches";

    public static RouteGroupBuilder MapAdminCarEndpoints(this RouteGroupBuilder api)
    {
        var cars = api.MapGroup("/admin/cars").WithTags("Admin: cars").RequireStaff(Permissions.FleetRead);

        // The store's list, in the company of X-Tenant-Id instead of the storefront host. Branch-aware
        // (ADR 18): unfiltered, as the public store shows it and the booking form needs it (a car can be
        // picked up at any branch); with scope=mine, a scoped member gets only the cars based at their branches.
        cars.MapGet("/", ListAsync).BranchAware().WithName("AdminListCars");
        cars.MapGet("/{id}", GetAsync).ScopedToCar("id").WithName("AdminGetCar");
        cars.MapPost("/", CreateAsync).RequirePermission(Permissions.FleetManage).BranchAware().WithName("AdminCreateCar");
        cars.MapPut("/{id}", UpdateAsync).RequirePermission(Permissions.FleetManage).ScopedToCar("id").WithName("AdminUpdateCar");
        cars.MapDelete("/{id}", DeactivateAsync).RequirePermission(Permissions.FleetManage).ScopedToCar("id").WithName("AdminDeactivateCar");
        // Bulk (each car as by its own route): a scoped member's cars outside their branches are "Car not found".
        cars.MapPost("/bulk/availability", SetAvailabilityAsync).RequirePermission(Permissions.FleetManage).BranchAware().WithName("AdminBulkCarAvailability");
        cars.MapPatch("/{id}/toggle", ToggleAsync).RequirePermission(Permissions.FleetManage).ScopedToCar("id").WithName("AdminToggleCar");
        // Express's upload limiter covers every route under /cars/:id/images.
        cars.MapPost("/{id}/images/url", AddImageAsync).RequirePermission(Permissions.FleetManage).ScopedToCar("id").RequireRateLimiting(RateLimiting.UploadsPolicy).WithName("AdminAddCarImageByUrl");
        cars.MapDelete("/{carId}/images/{imageId}", DeleteImageAsync).RequirePermission(Permissions.FleetManage).ScopedToCar("carId").RequireRateLimiting(RateLimiting.UploadsPolicy).WithName("AdminDeleteCarImage");

        return api;
    }

    private static Task<IResult> ListAsync(HttpContext context, RequestTenant tenant, ICarRepository repository, CancellationToken cancellationToken)
    {
        var raw = context.Request.Query;
        string? Value(string name) => raw.TryGetValue(name, out var value) ? value.ToString() : null;

        var query = CarListQuery.FromRaw(
            Value("category"), Value("fuel"), Value("transmission"), Value("price_min"), Value("price_max"),
            Value("search"), Value("sort"), Value("page"), Value("limit"));
        if (Value("scope") == "mine" && context.Staff().BranchIds is { } branchIds)
        {
            query = query with { HomeBranchIds = branchIds };
        }

        return CarEndpoints.ListAsync(tenant, repository, query, cancellationToken);
    }

    private static async Task<IResult> GetAsync(string id, RequestTenant tenant, IAdminCarRepository repository, CancellationToken cancellationToken) =>
        await repository.GetAsync(tenant.Id, id, cancellationToken) is { } car
            ? Results.Ok(new { car })
            : ErrorHandling.Error(StatusCodes.Status404NotFound, CarNotFound);

    private static async Task<IResult> CreateAsync(HttpContext context, RequestTenant tenant, IAdminCarRepository repository, CancellationToken cancellationToken)
    {
        var (body, bodyError) = await JsonBody.ReadObjectAsync(context.Request, cancellationToken);
        if (bodyError is not null)
        {
            return bodyError;
        }

        var (car, error) = AdminCarRequest.ReadNew(body);
        if (car is null)
        {
            return ErrorHandling.Error(StatusCodes.Status400BadRequest, error!);
        }

        // A scoped member adds cars only to their own branches (ADR 18).
        return BranchScopes.Covers(context.Staff().BranchIds, car.HomeBranchId, null)
            ? WriteResult(await repository.CreateAsync(tenant.Id, car, cancellationToken), StatusCodes.Status201Created)
            : ErrorHandling.Error(StatusCodes.Status400BadRequest, OutsideScope);
    }

    private static async Task<IResult> UpdateAsync(string id, HttpContext context, RequestTenant tenant, IAdminCarRepository repository, CancellationToken cancellationToken)
    {
        var (body, bodyError) = await JsonBody.ReadObjectAsync(context.Request, cancellationToken);
        if (bodyError is not null)
        {
            return bodyError;
        }

        var (changes, error) = AdminCarRequest.ReadChanges(body);
        if (changes is null)
        {
            // A missing car is answered first, as Express would (it checks after its UPDATE).
            return await repository.ExistsAsync(tenant.Id, id, cancellationToken)
                ? ErrorHandling.Error(StatusCodes.Status400BadRequest, error!)
                : ErrorHandling.Error(StatusCodes.Status404NotFound, CarNotFound);
        }

        // ...and cannot move one away from them, or untie it from every branch.
        if (changes.HomeBranchId.IsSet && !BranchScopes.Covers(context.Staff().BranchIds, changes.HomeBranchId.Value, null))
        {
            return ErrorHandling.Error(StatusCodes.Status400BadRequest, OutsideScope);
        }

        return WriteResult(await repository.UpdateAsync(tenant.Id, id, changes, cancellationToken), StatusCodes.Status200OK);
    }

    private static async Task<IResult> DeactivateAsync(string id, RequestTenant tenant, IAdminCarRepository repository, CancellationToken cancellationToken) =>
        await repository.DeactivateAsync(tenant.Id, id, cancellationToken)
            ? Results.Ok(new { message = "Car deactivated" })
            : ErrorHandling.Error(StatusCodes.Status404NotFound, CarNotFound);

    private static async Task<IResult> ToggleAsync(string id, RequestTenant tenant, IAdminCarRepository repository, CancellationToken cancellationToken) =>
        await repository.ToggleAsync(tenant.Id, id, cancellationToken) is { } car
            ? Results.Ok(new { car })
            : ErrorHandling.Error(StatusCodes.Status404NotFound, CarNotFound);

    private static async Task<IResult> SetAvailabilityAsync(
        HttpContext context, RequestTenant tenant, IAdminCarRepository repository, IBranchScopeRepository scopes, CancellationToken cancellationToken)
    {
        var (body, ids, error) = await BulkActions.ReadAsync(context.Request, cancellationToken);
        if (error is not null)
        {
            return error;
        }

        if (BulkRequest.ReadFlag(body, "is_available") is not { } available)
        {
            return ErrorHandling.Error(StatusCodes.Status400BadRequest, "is_available must be true or false");
        }

        var branchIds = context.Staff().BranchIds;
        return await BulkActions.RunAsync(context, ids, new { is_available = available }, async (id, token) =>
            (branchIds is null || await scopes.CarInScopeAsync(tenant.Id, id, branchIds, token))
            && await repository.SetAvailableAsync(tenant.Id, id, available, token)
                ? null
                : CarNotFound);
    }

    private static async Task<IResult> AddImageAsync(string id, HttpContext context, RequestTenant tenant, IAdminCarRepository repository, CancellationToken cancellationToken)
    {
        var (body, bodyError) = await JsonBody.ReadObjectAsync(context.Request, cancellationToken);
        if (bodyError is not null)
        {
            return bodyError;
        }

        var (image, error) = AdminCarRequest.ReadImage(body);
        if (image is null)
        {
            return ErrorHandling.Error(StatusCodes.Status400BadRequest, error!);
        }

        return await repository.AddImageAsync(tenant.Id, id, image, cancellationToken) is { } saved
            ? Results.Json(new { image = saved }, statusCode: StatusCodes.Status201Created)
            : ErrorHandling.Error(StatusCodes.Status404NotFound, CarNotFound);
    }

    private static async Task<IResult> DeleteImageAsync(string carId, string imageId, RequestTenant tenant, IAdminCarRepository repository, CancellationToken cancellationToken) =>
        await repository.DeleteImageAsync(tenant.Id, carId, imageId, cancellationToken)
            ? Results.Ok(new { message = "Image deleted" })
            : ErrorHandling.Error(StatusCodes.Status404NotFound, "Image not found");

    private static IResult WriteResult(CarWrite result, int successStatus) => result.Status switch
    {
        CarWriteStatus.NotFound => ErrorHandling.Error(StatusCodes.Status404NotFound, CarNotFound),
        CarWriteStatus.DuplicateSlug => ErrorHandling.Error(StatusCodes.Status409Conflict, "A car with this brand, model and year already exists"),
        CarWriteStatus.DuplicateLicensePlate => ErrorHandling.Error(StatusCodes.Status409Conflict, "A car with this license plate already exists"),
        CarWriteStatus.DuplicateVin => ErrorHandling.Error(StatusCodes.Status409Conflict, "A car with this VIN already exists"),
        CarWriteStatus.BranchNotFound => ErrorHandling.Error(StatusCodes.Status400BadRequest, "home_branch_id must be a branch of this company"),
        CarWriteStatus.BranchClosed => ErrorHandling.Error(StatusCodes.Status400BadRequest, "home_branch_id is a closed branch"),
        _ => Results.Json(new { car = result.Car }, statusCode: successStatus),
    };
}
