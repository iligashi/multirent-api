namespace NexoraRent.Core.Tenancy;

/// <summary>A staff user's active membership in an active (or trial) tenant, with its role keys.</summary>
public sealed record StaffMembership(string MembershipId, string TenantId, IReadOnlyList<string> Roles);

public interface IMembershipRepository
{
    /// <summary>
    /// The user's memberships that grant access right now: membership <c>active</c>, tenant
    /// <c>active</c> or <c>trial</c>. Read from the database on every call (ADR 6), so a removed
    /// membership or a suspended tenant stops working at once.
    /// </summary>
    Task<IReadOnlyList<StaffMembership>> ListActiveAsync(string userId, CancellationToken cancellationToken);
}

/// <summary>
/// The tenant a staff request runs in, established once by the staff access filter from a
/// validated membership. Never built from the request body.
/// </summary>
public sealed record StaffContext(string TenantId, string MembershipId, IReadOnlySet<string> Permissions)
{
    public bool Has(string permission) => Permissions.Contains(permission);
}

/// <summary>
/// Transitional (ADR 7, before "enforce"): the tenant that owns all existing data. Until every
/// repository filters by <see cref="StaffContext.TenantId"/>, staff may work only in this tenant,
/// otherwise staff of another tenant would read and change its rows.
/// </summary>
public interface IDataTenant
{
    /// <summary>The first tenant created, which the backfill assigned every row to; null when there is none yet.</summary>
    ValueTask<string?> IdAsync(CancellationToken cancellationToken);
}
