using Dapper;
using MySqlConnector;
using NexoraRent.Core.Pricing;
using NexoraRent.Infrastructure.Data;

namespace NexoraRent.Infrastructure.Pricing;

/// <summary>
/// Per-brand car prices (ADR 11). Every statement is scoped by tenant, and the composite foreign
/// keys refuse a car or brand of another company even if a check were missed.
/// </summary>
public sealed class BrandPriceRepository(MySqlConnectionFactory connections) : IBrandPriceRepository
{
    public async Task<CarBrandPrices?> ListForCarAsync(string tenantId, string carId, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT id AS CarId, price_per_day AS PricePerDay, price_per_week AS PricePerWeek
            FROM cars WHERE tenant_id = @tenantId AND id = @carId;

            SELECT b.id AS BrandId, b.slug AS BrandSlug, b.name AS BrandName, b.status AS BrandStatus,
                   bp.price_per_day AS PricePerDay, bp.price_per_week AS PricePerWeek, bp.updated_at AS UpdatedAt
            FROM brands b
            LEFT JOIN brand_car_prices bp ON bp.tenant_id = b.tenant_id AND bp.brand_id = b.id AND bp.car_id = @carId
            WHERE b.tenant_id = @tenantId
            ORDER BY b.created_at, b.name;
            """;

        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var results = await connection.QueryMultipleAsync(new CommandDefinition(sql, new { tenantId, carId }, cancellationToken: cancellationToken));
        var car = await results.ReadSingleOrDefaultAsync<CarRow>();
        if (car is null)
        {
            return null;
        }

        var brands = (await results.ReadAsync<BrandCarPrice>())
            .Select(brand => brand.UpdatedAt is { } updated ? brand with { UpdatedAt = DateTime.SpecifyKind(updated, DateTimeKind.Utc) } : brand)
            .ToList();
        return new CarBrandPrices(car.CarId, car.PricePerDay, car.PricePerWeek, brands);
    }

    public async Task<BrandPriceWriteStatus> SetAsync(string tenantId, string carId, string brandId, BrandPriceInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        await using var connection = await connections.OpenAsync(cancellationToken);
        if (await CheckAsync(connection, tenantId, carId, brandId, cancellationToken) is { } missing)
        {
            return missing;
        }

        try
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO brand_car_prices (tenant_id, brand_id, car_id, price_per_day, price_per_week)
                VALUES (@tenantId, @brandId, @carId, @day, @week)
                ON DUPLICATE KEY UPDATE price_per_day = VALUES(price_per_day), price_per_week = VALUES(price_per_week)
                """,
                new { tenantId, brandId, carId, day = input.PricePerDay, week = input.PricePerWeek },
                cancellationToken: cancellationToken));
        }
        catch (MySqlException exception) when (exception.ErrorCode == MySqlErrorCode.NoReferencedRow2)
        {
            // Deleted between the check and the write.
            return BrandPriceWriteStatus.CarNotFound;
        }

        return BrandPriceWriteStatus.Saved;
    }

    public async Task<BrandPriceWriteStatus> ClearAsync(string tenantId, string carId, string brandId, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        if (await CheckAsync(connection, tenantId, carId, brandId, cancellationToken) is { } missing)
        {
            return missing;
        }

        // Clearing a brand that has no override is a no-op, so a repeated clear is harmless.
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM brand_car_prices WHERE tenant_id = @tenantId AND brand_id = @brandId AND car_id = @carId",
            new { tenantId, brandId, carId }, cancellationToken: cancellationToken));
        return BrandPriceWriteStatus.Saved;
    }

    public async Task<bool> BrandExistsAsync(string tenantId, string brandId, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        return await TenantReferences.BrandExistsAsync(connection, tenantId, brandId, cancellationToken);
    }

    private static async Task<BrandPriceWriteStatus?> CheckAsync(
        MySqlConnection connection, string tenantId, string carId, string brandId, CancellationToken cancellationToken)
    {
        if (!await TenantReferences.CarExistsAsync(connection, tenantId, carId, cancellationToken))
        {
            return BrandPriceWriteStatus.CarNotFound;
        }

        return await TenantReferences.BrandExistsAsync(connection, tenantId, brandId, cancellationToken)
            ? null
            : BrandPriceWriteStatus.BrandNotFound;
    }

    private sealed class CarRow
    {
        public string CarId { get; init; } = string.Empty;
        public decimal PricePerDay { get; init; }
        public decimal? PricePerWeek { get; init; }
    }
}
