namespace NexoraRent.Core.Tenancy;

/// <summary>Checks of what a member limited to some branches may reach (ADR 18).</summary>
public interface IBranchScopeRepository
{
    /// <summary>Whether the company's booking <paramref name="reservationId"/> is picked up or returned at one of <paramref name="branchIds"/>.</summary>
    Task<bool> ReservationInScopeAsync(string tenantId, string reservationId, IReadOnlyList<string> branchIds, CancellationToken cancellationToken);

    /// <summary>Whether the company's car <paramref name="carId"/> is based at one of <paramref name="branchIds"/>; a car without a home branch is not.</summary>
    Task<bool> CarInScopeAsync(string tenantId, string carId, IReadOnlyList<string> branchIds, CancellationToken cancellationToken);

    /// <summary>Whether the company's delivery <paramref name="deliveryId"/> is for a booking picked up or returned at one of <paramref name="branchIds"/>.</summary>
    Task<bool> DeliveryInScopeAsync(string tenantId, string deliveryId, IReadOnlyList<string> branchIds, CancellationToken cancellationToken);
}
