using NexoraRent.Core.Platform;
using NexoraRent.Core.Tenancy;

namespace NexoraRent.UnitTests;

/// <summary>The platform role table of docs/adr/0009-platform-administration-and-support-access.md.</summary>
public class PlatformRolesTests
{
    public static TheoryData<string, string[]> Table => new()
    {
        { PlatformRoles.Security, [PlatformPermissions.TenantsRead, PlatformPermissions.TenantsStatus, PlatformPermissions.AuditRead, PlatformPermissions.SupportRead, PlatformPermissions.SupportWrite] },
        { PlatformRoles.Sre, [PlatformPermissions.TenantsRead, PlatformPermissions.AuditRead, PlatformPermissions.SupportRead] },
        { PlatformRoles.Billing, [PlatformPermissions.TenantsRead] },
        { PlatformRoles.Support, [PlatformPermissions.TenantsRead, PlatformPermissions.TenantsInviteOwner, PlatformPermissions.SupportRead] },
        { PlatformRoles.Sales, [PlatformPermissions.TenantsRead, PlatformPermissions.TenantsCreate] },
        { PlatformRoles.Auditor, [PlatformPermissions.TenantsRead, PlatformPermissions.AuditRead] },
    };

    [Theory]
    [MemberData(nameof(Table))]
    public void Each_role_grants_exactly_what_the_adr_lists(string role, string[] expected) =>
        Assert.Equal(expected.Order(StringComparer.Ordinal), PlatformRoles.PermissionsFor([role]).Order(StringComparer.Ordinal));

    [Fact]
    public void Only_the_owner_has_every_permission_and_only_the_owner_grants_roles()
    {
        Assert.Equal(PlatformPermissions.All, PlatformRoles.PermissionsFor([PlatformRoles.Owner]));
        Assert.All(PlatformRoles.Roles.Where(role => role != PlatformRoles.Owner),
            role => Assert.DoesNotContain(PlatformPermissions.StaffGrant, PlatformRoles.PermissionsFor([role])));
    }

    [Fact]
    public void Every_role_is_in_the_table_and_names_only_real_permissions()
    {
        Assert.Equal(7, PlatformRoles.Roles.Count());
        Assert.All(PlatformRoles.Roles, role => Assert.Subset(PlatformPermissions.All.ToHashSet(), PlatformRoles.PermissionsFor([role]).ToHashSet()));
    }

    [Fact]
    public void Tenant_roles_and_unknown_keys_grant_no_platform_permission()
    {
        Assert.Empty(PlatformRoles.PermissionsFor([TenantRoles.Owner, TenantRoles.Administrator, "superuser", ""]));
    }

    [Fact]
    public void Platform_and_tenant_permissions_never_share_a_name()
    {
        Assert.Empty(PlatformPermissions.All.Intersect(Permissions.All));
        Assert.Empty(RolePermissions.For(PlatformRoles.Roles));
    }
}
