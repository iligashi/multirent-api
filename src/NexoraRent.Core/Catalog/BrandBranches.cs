using System.Text.Json;

namespace NexoraRent.Core.Catalog;

/// <summary>
/// A company's storefront brand and the branches it offers (ADR 16). An empty
/// <see cref="BranchIds"/> means every branch.
/// </summary>
public sealed record AdminBrand
{
    public required string Id { get; init; }
    public required string Slug { get; init; }
    public required string Name { get; init; }
    public required string Status { get; init; }
    public IReadOnlyList<string> BranchIds { get; init; } = [];
}

public enum BrandBranchesStatus
{
    Saved,
    BrandNotFound,
    BranchNotFound,
}

public sealed record BrandBranchesResult(BrandBranchesStatus Status, AdminBrand? Brand = null);

/// <summary>The brands of a company and which branches each one offers (ADR 16).</summary>
public interface IBrandBranchRepository
{
    /// <summary>Every brand of the company, by name, with the branches it offers.</summary>
    Task<IReadOnlyList<AdminBrand>> ListBrandsAsync(string tenantId, CancellationToken cancellationToken);

    /// <summary>Replaces the brand's branches; an empty list offers every branch again.</summary>
    Task<BrandBranchesResult> SetBranchesAsync(string tenantId, string brandId, IReadOnlyList<string> branchIds, CancellationToken cancellationToken);
}

/// <summary>Reads the body of <c>PUT /admin/brands/{brandId}/branches</c>.</summary>
public static class BrandBranchesRequest
{
    public const int MaxBranches = 500;
    public const string Message = "branch_ids must be a list of at most 500 branch ids";

    /// <summary>The distinct ids in lower case, or the error.</summary>
    public static (IReadOnlyList<string>? BranchIds, string? Error) Read(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object
            || !body.TryGetProperty("branch_ids", out var value)
            || value.ValueKind != JsonValueKind.Array
            || value.GetArrayLength() > MaxBranches)
        {
            return (null, Message);
        }

        var ids = new List<string>(value.GetArrayLength());
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: 36 } id || !Guid.TryParse(id, out _))
            {
                return (null, Message);
            }

            ids.Add(id.ToLowerInvariant());
        }

        return ([.. ids.Distinct(StringComparer.Ordinal)], null);
    }
}
