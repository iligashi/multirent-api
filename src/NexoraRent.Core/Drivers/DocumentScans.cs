using System.Text.Json;
using NexoraRent.Core.Uploads;

namespace NexoraRent.Core.Drivers;

/// <summary>Scans and photos of a driver's licence and identity document (ADR 15).</summary>
public static class DocumentScanRules
{
    /// <summary>The company setting that allows uploads; off unless it is JSON <c>true</c>.</summary>
    public const string SettingKey = "document_scans_enabled";

    public static readonly string InvalidSettingMessage = $"{SettingKey} must be true or false";

    /// <summary>A phone photo of a card: larger than a storefront image allows.</summary>
    public const int MaxFileBytes = 8 * 1024 * 1024;

    public const int MaxPerDriver = 10;

    /// <summary>Scan files served at once; each is held in memory until its read is audited.</summary>
    public const int MaxConcurrentReads = 4;

    public const string ReadBusyMessage = "Too many scans are being opened right now; try again shortly";

    /// <summary>Scans of rentals closed this long ago are deleted (the owner's default).</summary>
    public static readonly TimeSpan KeepFor = TimeSpan.FromDays(90);

    /// <summary>Kept large and sharp enough to read a document number; metadata is still dropped.</summary>
    public static ImageLimits Image { get; } = new(MaxDimension: 2400, WebpQuality: 85, MaxInputPixels: 64_000_000);

    public static readonly IReadOnlySet<string> Kinds =
        new HashSet<string>(StringComparer.Ordinal) { "licence_front", "licence_back", "id_front", "id_back", "passport" };

    public static readonly string KindMessage = $"kind must be one of: {string.Join(", ", Kinds.Order(StringComparer.Ordinal))}";
    public const string FileRequiredMessage = "A scan needs one image in the file field";
    public const string DisabledMessage = "Document scans are turned off for this company";
    public static readonly string TooManyMessage = $"A driver can have at most {MaxPerDriver} scans";

    /// <summary>True when a setting value turns scans on or off: only JSON booleans.</summary>
    public static bool IsValidSetting(JsonElement value) => value.ValueKind is JsonValueKind.True or JsonValueKind.False;

    /// <summary>Whether a stored setting turns scans on; anything but <c>true</c> is off.</summary>
    public static bool IsEnabled(string? json) => json == "true";

    /// <summary>The object key of a scan: no names or document numbers, only ids.</summary>
    public static string ObjectKey(string tenantId, string scanId) => $"tenants/{tenantId}/scans/{scanId}";
}

/// <summary>A stored scan, as staff see it in a list.</summary>
public sealed record DocumentScan
{
    public required string Id { get; init; }
    public required string DriverId { get; init; }
    public required string Kind { get; init; }
    public long ByteSize { get; init; }
    public string? UploadedBy { get; init; }
    public string? UploadedByEmail { get; init; }
    public DateTime CreatedAt { get; init; }
}

/// <summary>A scan to record: re-encoded, stored under <see cref="ObjectKey"/>, not yet in the table.</summary>
public sealed record NewDocumentScan(string Id, string Kind, string ObjectKey, long ByteSize, string Sha256, string UploadedBy);

/// <summary>Where a scan's bytes are; <c>null</c> when there is no such scan in the company.</summary>
public sealed record StoredScanObject(string TenantId, string Id, string ObjectKey);

public enum ScanWriteStatus
{
    Saved,
    DriverNotFound,
    Disabled,
    TooMany,
}

public sealed record ScanWrite(ScanWriteStatus Status, DocumentScan? Scan = null);

public interface IDocumentScanRepository
{
    /// <summary>Whether the company has turned scans on.</summary>
    Task<bool> IsEnabledAsync(string tenantId, CancellationToken cancellationToken);

    /// <summary>The driver's scans, newest first; null when the driver is not on that rental of the company.</summary>
    Task<IReadOnlyList<DocumentScan>?> ListAsync(string tenantId, string reservationId, string driverId, CancellationToken cancellationToken);

    /// <summary>Records a stored scan, checking again under the driver's lock that it is allowed.</summary>
    Task<ScanWrite> AddAsync(string tenantId, string reservationId, string driverId, NewDocumentScan scan, CancellationToken cancellationToken);

    /// <summary>Where one scan is kept, or null.</summary>
    Task<StoredScanObject?> FindAsync(string tenantId, string reservationId, string driverId, string scanId, CancellationToken cancellationToken);

    /// <summary>The scans of one driver, so their objects can go before the driver does.</summary>
    Task<IReadOnlyList<StoredScanObject>> ListObjectsAsync(string tenantId, string reservationId, string driverId, CancellationToken cancellationToken);

    /// <summary>Scans of rentals closed before <paramref name="closedBefore"/>, drivers on hold left out; at most <paramref name="limit"/>.</summary>
    Task<IReadOnlyList<StoredScanObject>> ListExpiredAsync(DateTime closedBefore, int limit, CancellationToken cancellationToken);

    /// <summary>Removes the row of a scan whose object is gone.</summary>
    Task DeleteAsync(string tenantId, string scanId, CancellationToken cancellationToken);
}

/// <summary>Private storage for document scans: never public, read only through the API.</summary>
public interface IDocumentStorage
{
    Task PutAsync(string objectKey, byte[] webp, CancellationToken cancellationToken);

    /// <summary>The object's bytes, or null when it does not exist.</summary>
    Task<byte[]?> GetAsync(string objectKey, CancellationToken cancellationToken);

    /// <summary>Deletes the object; deleting one that is already gone is not an error.</summary>
    Task DeleteAsync(string objectKey, CancellationToken cancellationToken);
}
