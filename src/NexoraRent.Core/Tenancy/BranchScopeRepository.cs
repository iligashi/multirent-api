namespace NexoraRent.Core.Tenancy;

/// <summary>Checks of what a member limited to some branches may reach (ADR 18).</summary>
public interface IBranchScopeRepository
{
    /// <summary>Whether the company's booking <paramref name="reservationId"/> is picked up or returned at one of <paramref name="branchIds"/>.</summary>
    Task<bool> ReservationInScopeAsync(string tenantId, string reservationId, IReadOnlyList<string> branchIds, CancellationToken cancellationToken);
}
