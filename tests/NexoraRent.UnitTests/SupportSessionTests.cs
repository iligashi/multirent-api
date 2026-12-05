using System.Text.Json;
using NexoraRent.Core.Platform;
using NexoraRent.Core.Tenancy;

namespace NexoraRent.UnitTests;

/// <summary>What a support session may do, and what opening one asks for (ADR 9).</summary>
public class SupportSessionTests
{
    [Fact]
    public void A_read_session_has_every_read_permission_but_driver_documents_and_nothing_else()
    {
        var read = SupportSessions.PermissionsFor(SupportSessions.Read);

        Assert.Equal(
            Permissions.All
                .Where(permission => permission.EndsWith(".read", StringComparison.Ordinal) && permission != Permissions.CustomerDocumentsRead)
                .Order(StringComparer.Ordinal),
            read.Order(StringComparer.Ordinal));
        Assert.DoesNotContain(Permissions.CustomerDocumentsRead, read);
    }

    [Fact]
    public void A_write_session_can_see_and_record_driver_documents()
    {
        var write = SupportSessions.PermissionsFor(SupportSessions.Write);

        Assert.Contains(Permissions.CustomerDocumentsRead, write);
        Assert.Contains(Permissions.CustomerDocumentsManage, write);
    }

    [Fact]
    public void Only_owners_and_administrators_see_driver_documents()
    {
        foreach (var permission in new[] { Permissions.CustomerDocumentsRead, Permissions.CustomerDocumentsManage })
        {
            Assert.Equal(
                [TenantRoles.Administrator, TenantRoles.Owner],
                RolePermissions.Roles.Where(role => RolePermissions.For([role]).Contains(permission)).Order(StringComparer.Ordinal));
        }
    }

    [Fact]
    public void A_write_session_cannot_manage_staff_or_see_the_support_sessions()
    {
        var write = SupportSessions.PermissionsFor(SupportSessions.Write);

        Assert.DoesNotContain(Permissions.StaffManage, write);
        Assert.DoesNotContain(Permissions.StaffOwnersManage, write);
        Assert.DoesNotContain(Permissions.SupportSessionsView, write);
        Assert.DoesNotContain(Permissions.BillingManage, write);
        Assert.DoesNotContain(Permissions.StaffBranchManage, write);
        Assert.DoesNotContain(Permissions.BillingView, write);
        Assert.DoesNotContain(Permissions.BillingView, SupportSessions.PermissionsFor(SupportSessions.Read));
        Assert.Contains(Permissions.FleetManage, write);
        Assert.Contains(Permissions.ReservationsManage, write);
        Assert.Equal(Permissions.All.Count - 6, write.Count);
    }

    [Fact]
    public void Only_owners_and_administrators_see_the_support_sessions()
    {
        Assert.Equal(
            [TenantRoles.Administrator, TenantRoles.Owner],
            RolePermissions.Roles.Where(role => RolePermissions.For([role]).Contains(Permissions.SupportSessionsView)).Order(StringComparer.Ordinal));
        Assert.Empty(SupportSessions.PermissionsFor("admin"));
    }

    [Fact]
    public void Each_mode_needs_its_platform_permission()
    {
        Assert.Equal(PlatformPermissions.SupportRead, SupportSessions.PermissionFor(SupportSessions.Read));
        Assert.Equal(PlatformPermissions.SupportWrite, SupportSessions.PermissionFor(SupportSessions.Write));
    }

    [Fact]
    public void Opening_a_session_needs_a_reason_and_at_most_an_hour()
    {
        var (session, _) = SupportSessionRequest.ReadNew(Json("""{"reason":"  Ticket about a lost booking  "}"""));
        Assert.Equal(new NewSupportSession(SupportSessions.Read, "Ticket about a lost booking", null, SupportSessions.DefaultMinutes), session);

        var (full, _) = SupportSessionRequest.ReadNew(Json("""{"reason":"Fix prices","mode":"write","ticket_ref":"SUP-12","minutes":60}"""));
        Assert.Equal(new NewSupportSession(SupportSessions.Write, "Fix prices", "SUP-12", 60), full);

        Assert.Null(SupportSessionRequest.ReadNew(Json("{}")).Session);
        Assert.Null(SupportSessionRequest.ReadNew(Json("""{"reason":"ok"}""")).Session);
        Assert.Null(SupportSessionRequest.ReadNew(Json("""{"reason":"Look","minutes":61}""")).Session);
        Assert.Null(SupportSessionRequest.ReadNew(Json("""{"reason":"Look","minutes":0}""")).Session);
        Assert.Null(SupportSessionRequest.ReadNew(Json("""{"reason":"Look","mode":"admin"}""")).Session);
    }

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();
}
