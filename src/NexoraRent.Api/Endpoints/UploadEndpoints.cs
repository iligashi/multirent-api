using Microsoft.AspNetCore.Mvc;
using NexoraRent.Api.Auth;
using NexoraRent.Api.Http;
using NexoraRent.Core.Cars;
using NexoraRent.Core.Uploads;
using NexoraRent.Core.Tenancy;

namespace NexoraRent.Api.Endpoints;

/// <summary>
/// Ported from <c>server/src/routes/upload.routes.js</c> and the multipart
/// <c>POST /admin/cars/:id/images</c> of <c>admin.routes.js</c>. Both need a manager or owner,
/// count against the uploads rate limit and share the two-request processing gate.
/// </summary>
internal static class UploadEndpoints
{
    /// <summary>Three 3 MB files with their part headers, and the small text fields multer allows.</summary>
    private const long MaxCarImagesBody = 10 * 1024 * 1024;

    private const long MaxSingleUploadBody = 4 * 1024 * 1024;

    public static RouteGroupBuilder MapUploadEndpoints(this RouteGroupBuilder api)
    {
        api.MapGroup("/upload").RequireStaff().MapPost("/", UploadAsync)
            .RequirePermission(Permissions.MediaUpload)
            .RequireRateLimiting(RateLimiting.UploadsPolicy)
            .WithMetadata(new RequestSizeLimitAttribute(MaxSingleUploadBody))
            .WithTags("Uploads")
            .WithName("UploadImage");

        api.MapGroup("/admin/cars").RequireStaff(Permissions.FleetRead).MapPost("/{id}/images", UploadCarImagesAsync)
            .RequirePermission(Permissions.FleetManage)
            .ScopedToCar("id")
            .RequireRateLimiting(RateLimiting.UploadsPolicy)
            .WithMetadata(new RequestSizeLimitAttribute(MaxCarImagesBody))
            .WithTags("Admin: cars")
            .WithName("AdminUploadCarImages");

        return api;
    }

    private static async Task<IResult> UploadAsync(HttpContext context, UploadGate gate, ImageUploader uploader, CancellationToken cancellationToken)
    {
        using var slot = gate.TryEnter();
        if (slot is null)
        {
            return ErrorHandling.Error(StatusCodes.Status503ServiceUnavailable, ImageUploadRules.BusyMessage);
        }

        var (files, formError) = await ImageForm.ReadAsync(context.Request, "image", maxCount: 1, cancellationToken);
        if (formError is not null)
        {
            return formError;
        }

        if (files.Count == 0)
        {
            return ErrorHandling.Error(StatusCodes.Status400BadRequest, "No file uploaded");
        }

        var (images, error) = await uploader.SaveAsync(files, cancellationToken);
        return error ?? Results.Ok(new { url = images[0].Url });
    }

    private static async Task<IResult> UploadCarImagesAsync(
        string id, HttpContext context, RequestTenant tenant, UploadGate gate, ImageUploader uploader, IAdminCarRepository repository, CancellationToken cancellationToken)
    {
        using var slot = gate.TryEnter();
        if (slot is null)
        {
            return ErrorHandling.Error(StatusCodes.Status503ServiceUnavailable, ImageUploadRules.BusyMessage);
        }

        // As in Express, the form is read (and its limits applied) before the car is looked up.
        var (files, formError) = await ImageForm.ReadAsync(context.Request, "images", ImageUploadRules.MaxFiles, cancellationToken);
        if (formError is not null)
        {
            return formError;
        }

        if (!await repository.ExistsAsync(tenant.Id, id, cancellationToken))
        {
            return ErrorHandling.Error(StatusCodes.Status404NotFound, "Car not found");
        }

        if (files.Count == 0)
        {
            return ErrorHandling.Error(StatusCodes.Status400BadRequest, "No images uploaded");
        }

        var (stored, error) = await uploader.SaveAsync(files, cancellationToken);
        if (error is not null)
        {
            return error;
        }

        IReadOnlyList<AdminCarImage>? saved;
        try
        {
            saved = await repository.AddUploadedImagesAsync(tenant.Id, id, [.. stored.Select(image => image.Url)], cancellationToken);
        }
        catch
        {
            await uploader.RemoveAsync(stored);
            throw;
        }

        if (saved is null)
        {
            // The car was deleted while the files were processed.
            await uploader.RemoveAsync(stored);
            return ErrorHandling.Error(StatusCodes.Status404NotFound, "Car not found");
        }

        return Results.Json(new { images = saved }, statusCode: StatusCodes.Status201Created);
    }
}
