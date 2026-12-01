namespace NexoraRent.Core.Tenancy;

/// <summary>
/// Keys of the standard tenant roles (docs/adr/0006-rbac-permissions.md), stored in
/// <c>membership_role_assignments.role_key</c>. A key never changes once stored; the
/// permissions a role grants are defined in code and can change with a release.
/// </summary>
public static class TenantRoles
{
    public const string Owner = "tenant_owner";
    public const string Administrator = "tenant_admin";
    public const string BranchManager = "branch_manager";
    public const string OperationsManager = "operations_manager";
    public const string ReservationAgent = "reservation_agent";
    public const string FleetManager = "fleet_manager";
    public const string FleetTechnician = "fleet_technician";
    public const string FinanceManager = "finance_manager";
    public const string Accountant = "accountant";
    public const string MarketingManager = "marketing_manager";
    public const string ContentEditor = "content_editor";
    public const string CustomerSupportAgent = "customer_support_agent";
    public const string Auditor = "tenant_auditor";
    public const string DeliveryDriver = "delivery_driver";

    /// <summary>Exactly what <c>users.role = 'staff'</c> may do today, so the backfill changes nobody's access.</summary>
    public const string LegacyOperationsStaff = "operations_staff_legacy";

    /// <summary>
    /// The role a <c>users.role</c> value maps to while that column still exists (ADR 6,
    /// "Mapping today's roles"). Customers have no membership.
    /// </summary>
    public static IReadOnlyDictionary<string, string> FromLegacyUserRole { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["owner"] = Owner,
        ["manager"] = Administrator,
        ["staff"] = LegacyOperationsStaff,
        ["driver"] = DeliveryDriver,
    };

    /// <summary>The roles that may be assigned deliveries (what <c>users.role</c> staff, manager, owner and driver could).</summary>
    public static IReadOnlyList<string> Drivers { get; } = [Owner, Administrator, LegacyOperationsStaff, DeliveryDriver];

    /// <summary>
    /// The <c>role</c> the API shows for a staff user, for display and the admin's own navigation:
    /// <c>owner</c>, <c>manager</c>, <c>staff</c> or <c>driver</c> from the most senior standard role
    /// across their active memberships, and <c>none</c> without one. Access is never decided by
    /// it: every staff route checks the permissions of the request's own membership.
    /// </summary>
    public static string DisplayRole(bool hasActiveMembership, IReadOnlyCollection<string> roleKeys)
    {
        ArgumentNullException.ThrowIfNull(roleKeys);
        if (!hasActiveMembership)
        {
            return "none";
        }

        if (roleKeys.Contains(Owner))
        {
            return "owner";
        }

        if (roleKeys.Contains(Administrator))
        {
            return "manager";
        }

        return roleKeys.Count > 0 && roleKeys.All(key => key == DeliveryDriver) ? "driver" : "staff";
    }
}
