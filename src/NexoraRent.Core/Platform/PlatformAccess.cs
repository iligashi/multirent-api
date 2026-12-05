namespace NexoraRent.Core.Platform;

/// <summary>
/// The named permissions of the platform (docs/adr/0009-platform-administration-and-support-access.md).
/// They apply to <c>/api/v1/platform/*</c> only: a platform permission grants nothing inside a tenant.
/// </summary>
public static class PlatformPermissions
{
    public const string TenantsRead = "platform.tenants.read";
    public const string TenantsCreate = "platform.tenants.create";
    public const string TenantsStatus = "platform.tenants.status";
    public const string TenantsClose = "platform.tenants.close";
    public const string TenantsInviteOwner = "platform.tenants.invite_owner";
    public const string StaffGrant = "platform.staff.grant";
    public const string AuditRead = "platform.audit.read";
    public const string SupportRead = "platform.support.read";
    public const string SupportWrite = "platform.support.write";

    /// <summary>Make a company complimentary (never charged) or end that (ADR 21).</summary>
    public const string BillingManage = "platform.billing.manage";

    /// <summary>Every platform permission, for checks that the role table only names real ones.</summary>
    public static IReadOnlySet<string> All { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        TenantsRead, TenantsCreate, TenantsStatus, TenantsClose, TenantsInviteOwner, StaffGrant, AuditRead, SupportRead, SupportWrite,
        BillingManage,
    };
}

/// <summary>The platform roles of ADR 9 and what each grants; the keys are stored in <c>platform_staff_assignments</c>.</summary>
public static class PlatformRoles
{
    public const string Owner = "platform_owner";
    public const string Security = "platform_security";
    public const string Sre = "platform_sre";
    public const string Billing = "platform_billing";
    public const string Support = "platform_support";
    public const string Sales = "platform_sales";
    public const string Auditor = "platform_auditor";

    private static readonly Dictionary<string, IReadOnlySet<string>> ByRole = new(StringComparer.Ordinal)
    {
        [Owner] = PlatformPermissions.All,
        [Security] = Set(
            PlatformPermissions.TenantsRead, PlatformPermissions.TenantsStatus, PlatformPermissions.AuditRead,
            PlatformPermissions.SupportRead, PlatformPermissions.SupportWrite),
        [Sre] = Set(PlatformPermissions.TenantsRead, PlatformPermissions.AuditRead, PlatformPermissions.SupportRead),

        [Billing] = Set(PlatformPermissions.TenantsRead, PlatformPermissions.BillingManage),
        // Not tenants.invite_owner: an owner invitation is a permanent way into the company, with
        // none of a support session's limits (security review, December 2026).
        [Support] = Set(PlatformPermissions.TenantsRead, PlatformPermissions.SupportRead),
        [Sales] = Set(PlatformPermissions.TenantsRead, PlatformPermissions.TenantsCreate),
        [Auditor] = Set(PlatformPermissions.TenantsRead, PlatformPermissions.AuditRead),
    };

    /// <summary>The platform role keys.</summary>
    public static IEnumerable<string> Roles => ByRole.Keys;

    /// <summary>The union of what <paramref name="roleKeys"/> grant; an unknown key grants nothing.</summary>
    public static IReadOnlySet<string> PermissionsFor(IEnumerable<string> roleKeys)
    {
        var permissions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var role in roleKeys)
        {
            if (ByRole.TryGetValue(role, out var granted))
            {
                permissions.UnionWith(granted);
            }
        }

        return permissions;
    }

    private static HashSet<string> Set(params string[] permissions) => new(permissions, StringComparer.Ordinal);
}

/// <summary>Who a platform request runs as: no tenant, only the user's platform roles.</summary>
public sealed record PlatformContext(string UserId, IReadOnlyList<string> Roles, IReadOnlySet<string> Permissions)
{
    public bool Has(string permission) => Permissions.Contains(permission);
}

public interface IPlatformStaffRepository
{
    /// <summary>The user's platform role keys, read from the database on every call, so a revoked role stops working at once.</summary>
    Task<IReadOnlyList<string>> ListRolesAsync(string userId, CancellationToken cancellationToken);
}

public enum PlatformOwnerGrant
{
    /// <summary>The role was granted and the grant recorded in <c>platform_audit_events</c>.</summary>
    Granted,

    /// <summary>The user already was a platform owner; nothing changed.</summary>
    AlreadyOwner,

    /// <summary>No staff user has that email.</summary>
    UserNotFound,

    /// <summary>The user has no active membership in an open company, so is not known as staff.</summary>
    NotStaff,

    /// <summary>Another user already is a platform owner: the command grants only the first one.</summary>
    OwnerExists,
}
