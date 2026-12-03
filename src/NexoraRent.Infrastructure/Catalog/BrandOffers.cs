namespace NexoraRent.Infrastructure.Catalog;

/// <summary>
/// The one SQL rule for what a storefront brand offers (ADR 16), used by the branch list, the car
/// reads and the booking checks. It reads the parameter <c>@brandId</c>: null (no storefront
/// brand, staff routes) offers everything, and a brand with no <c>brand_branches</c> rows offers
/// every branch. Arguments are column names written in code, never request values.
/// </summary>
internal static class BrandOffers
{
    /// <summary>True when the brand offers the branch in <paramref name="branchColumn"/>.</summary>
    public static string Branch(string tenantColumn, string branchColumn) => $"""
        (@brandId IS NULL
         OR NOT EXISTS (SELECT 1 FROM brand_branches bo WHERE bo.tenant_id = {tenantColumn} AND bo.brand_id = @brandId)
         OR EXISTS (SELECT 1 FROM brand_branches bo WHERE bo.tenant_id = {tenantColumn} AND bo.brand_id = @brandId AND bo.branch_id = {branchColumn}))
        """;

    /// <summary>True when the brand offers the car of alias <paramref name="car"/>: no home branch, or an offered one.</summary>
    public static string Car(string car) =>
        $"({car}.home_branch_id IS NULL OR {Branch($"{car}.tenant_id", $"{car}.home_branch_id")})";
}
