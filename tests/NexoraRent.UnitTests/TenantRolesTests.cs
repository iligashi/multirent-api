using NexoraRent.Core.Tenancy;

namespace NexoraRent.UnitTests;

public class TenantRolesTests
{
    [Theory]
    [InlineData(false, new string[0], "none")]
    [InlineData(false, new[] { TenantRoles.Owner }, "none")]
    [InlineData(true, new string[0], "staff")]
    [InlineData(true, new[] { TenantRoles.Owner, TenantRoles.DeliveryDriver }, "owner")]
    [InlineData(true, new[] { TenantRoles.Administrator }, "manager")]
    [InlineData(true, new[] { TenantRoles.LegacyOperationsStaff }, "staff")]
    [InlineData(true, new[] { TenantRoles.FinanceManager }, "staff")]
    [InlineData(true, new[] { TenantRoles.DeliveryDriver }, "driver")]
    [InlineData(true, new[] { TenantRoles.DeliveryDriver, TenantRoles.Auditor }, "staff")]
    public void The_shown_role_is_the_most_senior_standard_role(bool hasActiveMembership, string[] roleKeys, string expected)
    {
        Assert.Equal(expected, TenantRoles.DisplayRole(hasActiveMembership, roleKeys));
    }

    [Fact]
    public void Every_role_that_could_drive_before_memberships_still_can()
    {
        Assert.Equal(
            new[] { TenantRoles.Owner, TenantRoles.Administrator, TenantRoles.LegacyOperationsStaff, TenantRoles.DeliveryDriver }.Order(StringComparer.Ordinal),
            TenantRoles.Drivers.Order(StringComparer.Ordinal));
    }
}
