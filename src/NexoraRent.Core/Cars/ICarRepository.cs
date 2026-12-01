using NexoraRent.Core.Reservations;

namespace NexoraRent.Core.Cars;

public interface ICarRepository
{
    Task<CarPage> ListAsync(string tenantId, CarListQuery query, CancellationToken cancellationToken);

    Task<IReadOnlyList<CarSummary>> ListFeaturedAsync(string tenantId, CancellationToken cancellationToken);

    /// <summary>Returns the car with its images and latest approved reviews, or null.</summary>
    Task<Car?> GetBySlugAsync(string tenantId, string slug, CancellationToken cancellationToken);

    /// <summary>
    /// Whether the car can be booked for the period. Returns null when the car does not exist.
    /// </summary>
    Task<bool?> IsAvailableAsync(string tenantId, string carId, BookingPeriod period, CancellationToken cancellationToken);

    Task<IReadOnlyList<BlockedPeriod>> ListBlockedPeriodsAsync(string tenantId, string carId, CancellationToken cancellationToken);
}
