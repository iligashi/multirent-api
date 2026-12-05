using System.Reflection;
using NexoraRent.Core.Tenancy;

namespace NexoraRent.UnitTests;

public class PermissionTests
{
    private static readonly string[] ManagerOnly =
    [
        Permissions.SettingsManage, Permissions.FleetManage, Permissions.MediaUpload, Permissions.PricingManage,
        Permissions.ExpensesManage, Permissions.MaintenanceManage, Permissions.LoyaltyManage,
        Permissions.NotificationsManage, Permissions.ReviewsModerate, Permissions.BlogManage, Permissions.StaffManage,
    ];

    [Fact]
    public void Owners_have_every_permission_and_administrators_all_but_managing_owners_and_billing()
    {
        Assert.Equal(Permissions.All, RolePermissions.For([TenantRoles.Owner]));
        Assert.Equal(
            Permissions.All.Except([Permissions.StaffOwnersManage, Permissions.BillingManage]).ToHashSet(),
            RolePermissions.For([TenantRoles.Administrator]).ToHashSet());
        Assert.All(
            RolePermissions.Roles.Where(role => role != TenantRoles.Owner),
            role =>
            {
                Assert.DoesNotContain(Permissions.StaffOwnersManage, RolePermissions.For([role]));
                Assert.DoesNotContain(Permissions.BillingManage, RolePermissions.For([role]));
            });
    }

    [Fact]
    public void Only_owners_and_administrators_see_billing()
    {
        Assert.Equal(
            [TenantRoles.Administrator, TenantRoles.Owner],
            RolePermissions.Roles.Where(role => RolePermissions.For([role]).Contains(Permissions.BillingView)).Order(StringComparer.Ordinal));
        Assert.False(Permissions.BillingView.EndsWith(".read", StringComparison.Ordinal));
    }

    [Fact]
    public void Legacy_staff_keep_exactly_what_the_staff_role_could_do()
    {
        var staff = RolePermissions.For([TenantRoles.LegacyOperationsStaff]);

        // Every read, and the three areas staff could already change. Driver documents are new
        // and for owners and administrators only (ADR 12).
        Assert.All(
            Permissions.All.Where(permission => permission.EndsWith(".read", StringComparison.Ordinal) && permission != Permissions.CustomerDocumentsRead),
            read => Assert.Contains(read, staff));
        Assert.DoesNotContain(Permissions.CustomerDocumentsRead, staff);
        Assert.Contains(Permissions.ReservationsManage, staff);
        Assert.Contains(Permissions.DeliveriesManage, staff);
        Assert.Contains(Permissions.MessagesUpdate, staff);

        // Nothing that was managers and owners only.
        Assert.All(ManagerOnly, permission => Assert.DoesNotContain(permission, staff));
    }

    [Fact]
    public void Drivers_cannot_use_the_admin_area()
    {
        Assert.Empty(RolePermissions.For([TenantRoles.DeliveryDriver]));
    }

    [Fact]
    public void Unknown_roles_grant_nothing_and_roles_add_up()
    {
        Assert.Empty(RolePermissions.For(["not_a_role"]));
        Assert.Empty(RolePermissions.For([]));

        var both = RolePermissions.For([TenantRoles.ContentEditor, TenantRoles.FleetTechnician]);
        Assert.Contains(Permissions.BlogManage, both);
        Assert.Contains(Permissions.MaintenanceManage, both);
        Assert.DoesNotContain(Permissions.ReservationsManage, both);
    }

    [Fact]
    public void Every_role_key_has_permissions_defined_and_grants_only_known_permissions()
    {
        var keys = typeof(TenantRoles).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field.IsLiteral)
            .Select(field => (string)field.GetRawConstantValue()!)
            .Order(StringComparer.Ordinal);

        Assert.Equal(keys, RolePermissions.Roles.Order(StringComparer.Ordinal));
        Assert.All(RolePermissions.Roles, role => Assert.Subset(Permissions.All.ToHashSet(), RolePermissions.For([role]).ToHashSet()));
    }

    [Fact]
    public void The_permission_catalogue_lists_every_constant()
    {
        var constants = typeof(Permissions).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field.IsLiteral)
            .Select(field => (string)field.GetRawConstantValue()!);

        Assert.Equal(constants.Order(StringComparer.Ordinal), Permissions.All.Order(StringComparer.Ordinal));
    }
}
