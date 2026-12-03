using Dapper;
using NexoraRent.Core.Catalog;
using NexoraRent.Infrastructure.Data;

namespace NexoraRent.Infrastructure.Catalog;

/// <summary>The branches each brand of a company offers (ADR 16); no rows means every branch.</summary>
public sealed class BrandBranchRepository(MySqlConnectionFactory connections) : IBrandBranchRepository
{
    private const string BrandColumns = "id AS Id, slug AS Slug, name AS Name, status AS Status";

    public async Task<IReadOnlyList<AdminBrand>> ListBrandsAsync(string tenantId, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        using var results = await connection.QueryMultipleAsync(new CommandDefinition(
            $"""
            SELECT {BrandColumns} FROM brands WHERE tenant_id = @tenantId ORDER BY name, id;
            SELECT brand_id AS BrandId, branch_id AS BranchId FROM brand_branches WHERE tenant_id = @tenantId ORDER BY branch_id;
            """,
            new { tenantId }, cancellationToken: cancellationToken));

        var brands = (await results.ReadAsync<AdminBrand>()).AsList();
        var branches = (await results.ReadAsync<(string BrandId, string BranchId)>())
            .ToLookup(row => row.BrandId, row => row.BranchId, StringComparer.OrdinalIgnoreCase);
        return [.. brands.Select(brand => brand with { BranchIds = [.. branches[brand.Id]] })];
    }

    /// <summary>
    /// One transaction with the brand's row locked, so two saves of one brand cannot interleave
    /// their deletes and inserts. Every id must be a branch of the company.
    /// </summary>
    public async Task<BrandBranchesResult> SetBranchesAsync(string tenantId, string brandId, IReadOnlyList<string> branchIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(branchIds);
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var brand = await connection.QuerySingleOrDefaultAsync<AdminBrand>(new CommandDefinition(
            $"SELECT {BrandColumns} FROM brands WHERE tenant_id = @tenantId AND id = @brandId FOR UPDATE",
            new { tenantId, brandId }, transaction, cancellationToken: cancellationToken));
        if (brand is null)
        {
            return new BrandBranchesResult(BrandBranchesStatus.BrandNotFound);
        }

        if (branchIds.Count > 0)
        {
            // An array, not the list: JsonStringListHandler would bind an IReadOnlyList<string> as one JSON string.
            var known = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(*) FROM branches WHERE tenant_id = @tenantId AND id IN @branchIds",
                new { tenantId, branchIds = branchIds.ToArray() }, transaction, cancellationToken: cancellationToken));
            if (known != branchIds.Count)
            {
                return new BrandBranchesResult(BrandBranchesStatus.BranchNotFound);
            }
        }

        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM brand_branches WHERE tenant_id = @tenantId AND brand_id = @brandId",
            new { tenantId, brandId = brand.Id }, transaction, cancellationToken: cancellationToken));
        await connection.ExecuteAsync(new CommandDefinition(
            "INSERT INTO brand_branches (tenant_id, brand_id, branch_id) VALUES (@tenantId, @brandId, @branchId)",
            branchIds.Select(branchId => new { tenantId, brandId = brand.Id, branchId }), transaction, cancellationToken: cancellationToken));

        await transaction.CommitAsync(cancellationToken);
        return new BrandBranchesResult(BrandBranchesStatus.Saved, brand with { BranchIds = [.. branchIds.Order(StringComparer.Ordinal)] });
    }
}
