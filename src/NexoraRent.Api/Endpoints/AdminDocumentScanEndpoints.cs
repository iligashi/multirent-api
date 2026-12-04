using System.Security.Cryptography;
using Microsoft.Net.Http.Headers;
using NexoraRent.Api.Auth;
using NexoraRent.Api.Http;
using NexoraRent.Core.Drivers;
using NexoraRent.Core.Tenancy;
using NexoraRent.Core.Uploads;

namespace NexoraRent.Api.Endpoints;

/// <summary>
/// Scans of a driver's documents (ADR 15). They follow the driver routes' rules (ADR 12):
/// customers.documents.read to see them, customers.documents.manage to add or remove them, and
/// every request, reads included, is audited. The bytes come only from here, never from a link
/// to the bucket.
/// </summary>
internal static partial class AdminDocumentScanEndpoints
{
    private const string DriverNotFound = "Driver not found";
    private const string ScanNotFound = "Scan not found";

    /// <summary>One image and a <c>kind</c>; nothing else is read.</summary>
    private static readonly FormLimits ScanForm = new(DocumentScanRules.MaxFileBytes, MaxFiles: 1, MaxFields: 2, MaxFieldBytes: 64, MaxParts: 3);

    public static RouteGroupBuilder MapAdminDocumentScanEndpoints(this RouteGroupBuilder api)
    {
        var scans = api.MapGroup("/admin/reservations/{reservationId}/drivers/{driverId}/scans")
            .WithTags("Admin: drivers")
            .RequireStaff(Permissions.CustomerDocumentsRead)
            .ScopedToReservation("reservationId")
            .AuditReads();

        scans.MapGet("/", ListAsync).WithName("AdminListDocumentScans");
        scans.MapGet("/{scanId}/file", FileAsync).WithName("AdminGetDocumentScanFile");
        scans.MapPost("/", UploadAsync).RequirePermission(Permissions.CustomerDocumentsManage).RequireRateLimiting(RateLimiting.UploadsPolicy).WithName("AdminUploadDocumentScan");
        scans.MapDelete("/{scanId}", DeleteAsync).RequirePermission(Permissions.CustomerDocumentsManage).WithName("AdminDeleteDocumentScan");

        return api;
    }

    private static async Task<IResult> ListAsync(
        string reservationId, string driverId, RequestTenant tenant, IDocumentScanRepository scans, CancellationToken cancellationToken)
    {
        var list = await scans.ListAsync(tenant.Id, reservationId, driverId, cancellationToken);
        return list is null
            ? ErrorHandling.Error(StatusCodes.Status404NotFound, DriverNotFound)
            : Results.Ok(new { enabled = await scans.IsEnabledAsync(tenant.Id, cancellationToken), scans = list });
    }

    private static async Task<IResult> FileAsync(
        string reservationId, string driverId, string scanId, HttpContext context, RequestTenant tenant, DocumentScanReadGate gate,
        IDocumentScanRepository scans, IDocumentStorage storage, CancellationToken cancellationToken)
    {
        // Held to the end of the request, past the audit middleware sending its copy.
        var slot = gate.TryEnter();
        if (slot is null)
        {
            return ErrorHandling.Error(StatusCodes.Status503ServiceUnavailable, DocumentScanRules.ReadBusyMessage);
        }

        context.Response.RegisterForDispose(slot);
        if (await scans.FindAsync(tenant.Id, reservationId, driverId, scanId, cancellationToken) is not { } scan
            || await storage.GetAsync(scan.ObjectKey, cancellationToken) is not { } bytes)
        {
            return ErrorHandling.Error(StatusCodes.Status404NotFound, ScanNotFound);
        }

        // A personal document: never cached by the browser or anything between.
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers[HeaderNames.ContentDisposition] = "inline; filename=\"scan.webp\"";
        return Results.Bytes(bytes, "image/webp");
    }

    private static async Task<IResult> UploadAsync(
        string reservationId, string driverId, HttpContext context, RequestTenant tenant, UploadGate gate, IImageOptimizer optimizer,
        IDocumentScanRepository scans, IDocumentStorage storage, ILogger<DocumentScanUpload> logger, CancellationToken cancellationToken)
    {
        using var slot = gate.TryEnter();
        if (slot is null)
        {
            return ErrorHandling.Error(StatusCodes.Status503ServiceUnavailable, ImageUploadRules.BusyMessage);
        }

        // Both checked again under the driver's lock when the row is written; checking here answers
        // another company's driver, or a company with scans off, before any of the body is read.
        if (await scans.ListAsync(tenant.Id, reservationId, driverId, cancellationToken) is null)
        {
            return ErrorHandling.Error(StatusCodes.Status404NotFound, DriverNotFound);
        }

        if (!await scans.IsEnabledAsync(tenant.Id, cancellationToken))
        {
            return ErrorHandling.Error(StatusCodes.Status409Conflict, DocumentScanRules.DisabledMessage);
        }

        var (files, fields, formError) = await ImageForm.ReadAsync(context.Request, "file", maxCount: 1, ScanForm, cancellationToken);
        if (formError is not null)
        {
            return formError;
        }

        if (!fields.TryGetValue("kind", out var kind) || !DocumentScanRules.Kinds.Contains(kind))
        {
            return ErrorHandling.Error(StatusCodes.Status400BadRequest, DocumentScanRules.KindMessage);
        }

        if (files.Count != 1)
        {
            return ErrorHandling.Error(StatusCodes.Status400BadRequest, DocumentScanRules.FileRequiredMessage);
        }

        var image = optimizer.Optimize(files[0], DocumentScanRules.Image);
        if (image.Webp is null)
        {
            return ErrorHandling.Error(StatusCodes.Status400BadRequest, image.Error!);
        }

        var id = Guid.NewGuid().ToString();
        var key = DocumentScanRules.ObjectKey(tenant.Id, id);
        var scan = new NewDocumentScan(id, kind, key, image.Webp.Length, Convert.ToHexStringLower(SHA256.HashData(image.Webp)), context.CurrentUser()!.Id);

        await storage.PutAsync(key, image.Webp, cancellationToken);
        ScanWrite written;
        try
        {
            written = await scans.AddAsync(tenant.Id, reservationId, driverId, scan, cancellationToken);
        }
        catch
        {
            await RemoveObjectAsync(storage, key, logger);
            throw;
        }

        if (written.Status != ScanWriteStatus.Saved)
        {
            await RemoveObjectAsync(storage, key, logger);
        }

        return written.Status switch
        {
            ScanWriteStatus.Saved => Results.Json(new { scan = written.Scan }, statusCode: StatusCodes.Status201Created),
            ScanWriteStatus.DriverNotFound => ErrorHandling.Error(StatusCodes.Status404NotFound, DriverNotFound),
            ScanWriteStatus.Disabled => ErrorHandling.Error(StatusCodes.Status409Conflict, DocumentScanRules.DisabledMessage),
            ScanWriteStatus.TooMany => ErrorHandling.Error(StatusCodes.Status409Conflict, DocumentScanRules.TooManyMessage),
            _ => throw new InvalidOperationException($"Unknown scan write status {written.Status}"),
        };
    }

    private static async Task<IResult> DeleteAsync(
        string reservationId, string driverId, string scanId, RequestTenant tenant,
        IDocumentScanRepository scans, IDocumentStorage storage, CancellationToken cancellationToken)
    {
        if (await scans.FindAsync(tenant.Id, reservationId, driverId, scanId, cancellationToken) is not { } scan)
        {
            return ErrorHandling.Error(StatusCodes.Status404NotFound, ScanNotFound);
        }

        await DocumentScanRemoval.RemoveAsync([scan], scans, storage, cancellationToken);
        return Results.Ok(new { removed = scanId });
    }

    /// <summary>Removes an object whose row was not written; a failure is logged, not thrown.</summary>
    private static async Task RemoveObjectAsync(IDocumentStorage storage, string key, ILogger logger)
    {
        try
        {
            // Clean up even if the client went away.
            await storage.DeleteAsync(key, CancellationToken.None);
        }
        catch (Exception exception)
        {
            LogCleanupFailed(logger, exception, key);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "A document scan object without a row could not be removed: {ObjectKey}")]
    private static partial void LogCleanupFailed(ILogger logger, Exception exception, string objectKey);
}

/// <summary>The logger category of scan uploads.</summary>
internal sealed class DocumentScanUpload;

/// <summary>Deletes scans the safe way round: the object first, then its row (ADR 15).</summary>
internal static class DocumentScanRemoval
{
    /// <summary>If an object cannot be deleted the exception stops the run, and its row stays for the next try.</summary>
    public static async Task<int> RemoveAsync(
        IEnumerable<StoredScanObject> objects, IDocumentScanRepository scans, IDocumentStorage storage, CancellationToken cancellationToken)
    {
        var removed = 0;
        foreach (var scan in objects)
        {
            await storage.DeleteAsync(scan.ObjectKey, cancellationToken);
            await scans.DeleteAsync(scan.TenantId, scan.Id, cancellationToken);
            removed++;
        }

        return removed;
    }
}
