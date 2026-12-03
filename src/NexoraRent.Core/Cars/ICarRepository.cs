using NexoraRent.Core.Reservations;

namespace NexoraRent.Core.Cars;

public interface ICarRepository
{
    // brandId: the storefront brand whose price overrides apply (ADR 11); null for the car's own prices.
    Task<CarPage> ListAsync(string tenantId, string? brandId, CarListQuery query, CancellationToken cancellationToken);

    Task<IReadOnlyList<CarSummary>> ListFeaturedAsync(string tenantId, string? brandId, CancellationToken cancellationToken);

    /// <summary>Returns the car with its images and latest approved reviews, or null.</summary>
    Task<Car?> GetBySlugAsync(string tenantId, string? brandId, string slug, CancellationToken cancellationToken);

    /// <summary>
    /// Whether the car can be booked for the period. Returns null when the car does not exist.
    /// </summary>
    Task<bool?> IsAvailableAsync(string tenantId, string carId, BookingPeriod period, CancellationToken cancellationToken);

    Task<IReadOnlyList<BlockedPeriod>> ListBlockedPeriodsAsync(string tenantId, string carId, CancellationToken cancellationToken);
}
