namespace NexoraRent.Core.Tenancy;

/// <summary>
/// A staff user's active membership in an active (or trial) tenant, with its role keys and its
/// branch scope (ADR 18): null for the whole company.
/// </summary>
public sealed record StaffMembership(string MembershipId, string TenantId, IReadOnlyList<string> Roles, IReadOnlyList<string>? BranchIds = null);

/// <summary>A company the staff user can work in, for the admin app's company picker.</summary>
public sealed record StaffCompany(string Id, string Slug, string Name, string Status, IReadOnlyList<string> Roles, IReadOnlyList<string>? BranchIds = null);

public interface IMembershipRepository
{
    /// <summary>
    /// The user's memberships that grant access right now: membership <c>active</c>, tenant
    /// <c>active</c> or <c>trial</c>. Read from the database on every call (ADR 6), so a removed
    /// membership or a suspended tenant stops working at once.
    /// </summary>
    Task<IReadOnlyList<StaffMembership>> ListActiveAsync(string userId, CancellationToken cancellationToken);

    /// <summary>The companies of <see cref="ListActiveAsync"/>, with their slug, name and status, ordered by name.</summary>
    Task<IReadOnlyList<StaffCompany>> ListCompaniesAsync(string userId, CancellationToken cancellationToken);
}

/// <summary>
/// The tenant a staff request runs in, established once by the staff access filter from a
/// validated membership, or from an open support session of the platform (ADR 9), never both.
/// Never built from the request body. <paramref name="BranchIds"/> is the member's branch scope
/// (ADR 18): null for the whole company.
/// </summary>
public sealed record StaffContext(
    string TenantId, string? MembershipId, IReadOnlySet<string> Permissions, string? SupportSessionId = null, IReadOnlyList<string>? BranchIds = null)
{
    public bool Has(string permission) => Permissions.Contains(permission);

    /// <summary>Whether the member is limited to some branches.</summary>
    public bool IsScoped => BranchIds is not null;
}

/// <summary>Branch scopes (ADR 18): which branches a member works in.</summary>
public static class BranchScopes
{
    /// <summary>
    /// The scope a member's rows give: null (the whole company) when there are none, and always
    /// for an owner, whose rows are ignored.
    /// </summary>
    public static IReadOnlyList<string>? Effective(IReadOnlyCollection<string> roles, IReadOnlyCollection<string> branchIds)
    {
        ArgumentNullException.ThrowIfNull(roles);
        ArgumentNullException.ThrowIfNull(branchIds);
        return branchIds.Count == 0 || roles.Contains(TenantRoles.Owner) ? null : [.. branchIds.Order(StringComparer.Ordinal)];
    }

    /// <summary>Whether a booking picked up at <paramref name="pickup"/> and returned at <paramref name="dropoff"/> is within the scope.</summary>
    public static bool Covers(IReadOnlyCollection<string>? scope, string? pickup, string? dropoff) =>
        scope is null
        || (pickup is not null && scope.Contains(pickup, StringComparer.OrdinalIgnoreCase))
        || (dropoff is not null && scope.Contains(dropoff, StringComparer.OrdinalIgnoreCase));
}

/// <summary>
/// Transitional: the tenant that owns all existing data. Until customers have per-tenant accounts
/// (ADR 4), every storefront, by host or without one, belongs to this tenant, and staff may work
/// only in it.
/// </summary>
public interface IDataTenant
{
    /// <summary>The first tenant created, which the backfill assigned every row to; null when there is none yet.</summary>
    ValueTask<string?> IdAsync(CancellationToken cancellationToken);
}
