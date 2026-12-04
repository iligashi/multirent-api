using NexoraRent.Api.Auth;
using NexoraRent.Api.Http;
using NexoraRent.Core.Cars;
using NexoraRent.Core.Tenancy;

namespace NexoraRent.Api.Endpoints;

/// <summary>
/// Ported from the car routes of <c>server/src/routes/admin.routes.js</c>. Staff can read a car;
/// every write needs a manager or owner. The multipart image upload is in <see cref="UploadEndpoints"/>.
/// </summary>
internal static class AdminCarEndpoints
{
    private const string CarNotFound = "Car not found";

    public static RouteGroupBuilder MapAdminCarEndpoints(this RouteGroupBuilder api)
    {
        var cars = api.MapGroup("/admin/cars").WithTags("Admin: cars").RequireStaff(Permissions.FleetRead);

        // The store's list, in the company of X-Tenant-Id instead of the storefront host. Branch-aware
        // unfiltered (ADR 18): it is what the public store shows, and the booking form needs it.
        cars.MapGet("/", CarEndpoints.ListCars).BranchAware().WithName("AdminListCars");
        cars.MapGet("/{id}", GetAsync).WithName("AdminGetCar");
        cars.MapPost("/", CreateAsync).RequirePermission(Permissions.FleetManage).WithName("AdminCreateCar");
        cars.MapPut("/{id}", UpdateAsync).RequirePermission(Permissions.FleetManage).WithName("AdminUpdateCar");
        cars.MapDelete("/{id}", DeactivateAsync).RequirePermission(Permissions.FleetManage).WithName("AdminDeactivateCar");
        cars.MapPatch("/{id}/toggle", ToggleAsync).RequirePermission(Permissions.FleetManage).WithName("AdminToggleCar");
        // Express's upload limiter covers every route under /cars/:id/images.
        cars.MapPost("/{id}/images/url", AddImageAsync).RequirePermission(Permissions.FleetManage).RequireRateLimiting(RateLimiting.UploadsPolicy).WithName("AdminAddCarImageByUrl");
        cars.MapDelete("/{carId}/images/{imageId}", DeleteImageAsync).RequirePermission(Permissions.FleetManage).RequireRateLimiting(RateLimiting.UploadsPolicy).WithName("AdminDeleteCarImage");

        return api;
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
        return car is null
            ? ErrorHandling.Error(StatusCodes.Status400BadRequest, error!)
            : WriteResult(await repository.CreateAsync(tenant.Id, car, cancellationToken), StatusCodes.Status201Created);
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
