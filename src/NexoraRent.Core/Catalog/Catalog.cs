using System.Text.Json;

namespace NexoraRent.Core.Catalog;

/// <summary>A place the company rents from: a booking's pick-up and return point (<c>branches</c>, ADR 14).</summary>
public sealed record Branch
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string? Address { get; init; }
    public string? City { get; init; }
    public decimal? Lat { get; init; }
    public decimal? Lng { get; init; }
    public bool IsActive { get; init; }
}

/// <summary>The fields of a branch as staff send them: every field, for a create or a replace.</summary>
public sealed record BranchFields(string Name, string? Address, string? City, decimal? Lat, decimal? Lng, bool IsActive);

public enum BranchWriteStatus
{
    Saved,
    NotFound,
    DuplicateName,
}

public sealed record BranchWriteResult(BranchWriteStatus Status, Branch? Branch = null);

/// <summary>An optional add-on such as a child seat or GPS (<c>extras</c> table).</summary>
public sealed record Extra
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public decimal PricePerDay { get; init; }
    public string? Icon { get; init; }
    public bool IsActive { get; init; }
}

public interface ICatalogRepository
{
    /// <summary>
    /// Active branches, ordered by name: the ones a booking may use. With a storefront brand, only
    /// the ones it offers (ADR 16); null means every branch.
    /// </summary>
    Task<IReadOnlyList<Branch>> ListActiveBranchesAsync(string tenantId, string? brandId, CancellationToken cancellationToken);

    /// <summary>Every branch, active or not, ordered by name.</summary>
    Task<IReadOnlyList<Branch>> ListBranchesAsync(string tenantId, CancellationToken cancellationToken);

    /// <summary>Adds a branch, unless the company already has one of that name.</summary>
    Task<BranchWriteResult> CreateBranchAsync(string tenantId, BranchFields fields, CancellationToken cancellationToken);

    /// <summary>Replaces a branch's fields, unless another branch of the company has that name.</summary>
    Task<BranchWriteResult> UpdateBranchAsync(string tenantId, string id, BranchFields fields, CancellationToken cancellationToken);

    /// <summary>Active extras, ordered by name.</summary>
    Task<IReadOnlyList<Extra>> ListActiveExtrasAsync(string tenantId, CancellationToken cancellationToken);
}

/// <summary>Reads the body of <c>POST</c> and <c>PUT /admin/branches</c>.</summary>
public static class BranchRequest
{
    public const string CoordinatesMessage = "lat and lng must be given together";

    private const int MaxNameLength = 200;
    private const int MaxCityLength = 100;
    private const int CoordinateScale = 7;

    /// <summary>
    /// A create may leave <c>is_active</c> out (a new branch is open); a replace must send it, so
    /// a form that forgot the field cannot reopen a closed branch.
    /// </summary>
    public static (BranchFields? Fields, string? Error) Read(JsonElement body, bool isCreate)
    {
        var reader = new BodyReader(body);
        var name = reader.RequiredText("name", MaxNameLength)?.Trim();
        var address = reader.OptionalText("address", BodyReader.TextColumnBytes)?.Trim();
        var city = reader.OptionalText("city", MaxCityLength)?.Trim();

        // 0 is a real coordinate (the equator, Greenwich), so only a blank field means "none".
        var lat = reader.IsBlank("lat") ? (decimal?)null : reader.DecimalInRange("lat", -90, 90, CoordinateScale);
        var lng = reader.IsBlank("lng") ? (decimal?)null : reader.DecimalInRange("lng", -180, 180, CoordinateScale);
        if (lat.HasValue != lng.HasValue)
        {
            reader.Fail<bool>(CoordinatesMessage);
        }

        var isActive = (isCreate && !reader.Has("is_active", out _)) || reader.Flag("is_active");

        return reader.Error is null
            ? (new BranchFields(name!, Blank(address), Blank(city), lat, lng, isActive), null)
            : (null, reader.Error);
    }

    private static string? Blank(string? text) => string.IsNullOrEmpty(text) ? null : text;
}
