using System.Text.Json;

namespace NexoraRent.Core.Pricing;

/// <summary>
/// One storefront brand of the company and its price override for a car (ADR 11). The prices are
/// null when the brand sells the car at the car's own prices.
/// </summary>
public sealed record BrandCarPrice
{
    public required string BrandId { get; init; }
    public required string BrandSlug { get; init; }
    public required string BrandName { get; init; }
    public required string BrandStatus { get; init; }
    public decimal? PricePerDay { get; init; }
    public decimal? PricePerWeek { get; init; }
    public DateTime? UpdatedAt { get; init; }
}

/// <summary>A car's own prices and every brand's override of them.</summary>
public sealed record CarBrandPrices(string CarId, decimal PricePerDay, decimal? PricePerWeek, IReadOnlyList<BrandCarPrice> Brands);

/// <summary>A brand's prices for a car. No week price means the car has none on that brand.</summary>
public sealed record BrandPriceInput(decimal PricePerDay, decimal? PricePerWeek)
{
    public static (BrandPriceInput? Input, string? Error) Read(JsonElement body)
    {
        var reader = new BodyReader(body);
        var day = reader.PositiveDecimal("price_per_day", BodyReader.MaxMoney);
        decimal? week = reader.IsBlank("price_per_week") ? null : reader.PositiveDecimal("price_per_week", BodyReader.MaxMoney);
        return reader.Error is null ? (new BrandPriceInput(day, week), null) : (null, reader.Error);
    }
}

public enum BrandPriceWriteStatus
{
    Saved,
    CarNotFound,
    BrandNotFound,
}

public interface IBrandPriceRepository
{
    /// <summary>The car's prices with every brand of the company, or null when the car is not the company's.</summary>
    Task<CarBrandPrices?> ListForCarAsync(string tenantId, string carId, CancellationToken cancellationToken);

    /// <summary>Sets or replaces the brand's prices for the car. Car and brand must both be the company's.</summary>
    Task<BrandPriceWriteStatus> SetAsync(string tenantId, string carId, string brandId, BrandPriceInput input, CancellationToken cancellationToken);

    /// <summary>Removes the override, so the brand sells the car at the car's own prices again.</summary>
    Task<BrandPriceWriteStatus> ClearAsync(string tenantId, string carId, string brandId, CancellationToken cancellationToken);

    Task<bool> BrandExistsAsync(string tenantId, string brandId, CancellationToken cancellationToken);
}
