using System.Text.Json;
using NexoraRent.Core.Tenancy;

namespace NexoraRent.UnitTests;

/// <summary>The rules and request bodies of a company's own staff management (ADR 17).</summary>
public class CompanyStaffTests
{
    private const string Me = "me";
    private const string Them = "them";

    private static readonly StaffActor Owner = new(Me, ManagesOwners: true, SignedInRecently: true);
    private static readonly StaffActor Admin = new(Me, ManagesOwners: false);
    private static readonly string[] TwoBranches = ["b1", "b2"];
    private static readonly string[] SortedBranches = ["a", "b"];

    [Theory]
    [InlineData(true, TenantRoles.Owner, StaffChangeStatus.Changed)]
    [InlineData(false, TenantRoles.Owner, StaffChangeStatus.OwnersOnly)]
    [InlineData(false, TenantRoles.Administrator, StaffChangeStatus.Changed)]
    [InlineData(false, TenantRoles.ReservationAgent, StaffChangeStatus.Changed)]
    public void Only_owners_invite_owners(bool managesOwners, string role, StaffChangeStatus expected) =>
        Assert.Equal(expected, CompanyStaffRules.CheckInvitation(new StaffActor(Me, managesOwners, SignedInRecently: true), role));

    [Fact]
    public void Owner_changes_need_a_recent_sign_in()
    {
        var stale = Owner with { SignedInRecently = false };
        Assert.Equal(StaffChangeStatus.RecentSignInRequired, CompanyStaffRules.CheckInvitation(stale, TenantRoles.Owner));
        Assert.Equal(StaffChangeStatus.Changed, CompanyStaffRules.CheckInvitation(stale, TenantRoles.Accountant));
        Assert.Equal(StaffChangeStatus.RecentSignInRequired, CompanyStaffRules.CheckChange(stale, Them, [TenantRoles.Accountant], [TenantRoles.Owner]));
        Assert.Equal(StaffChangeStatus.RecentSignInRequired, CompanyStaffRules.CheckChange(stale, Them, [TenantRoles.Owner], newRoles: null));
        Assert.Equal(StaffChangeStatus.Changed, CompanyStaffRules.CheckChange(stale, Them, [TenantRoles.Accountant], [TenantRoles.FinanceManager]));

        // Refusals that do not depend on it come first.
        Assert.Equal(StaffChangeStatus.Self, CompanyStaffRules.CheckChange(stale, Me, [TenantRoles.Owner], newRoles: null));
        Assert.Equal(StaffChangeStatus.OwnersOnly, CompanyStaffRules.CheckChange(Admin, Them, [TenantRoles.Owner], newRoles: null));
        Assert.Equal(StaffChangeStatus.OwnerUnscoped, CompanyStaffRules.CheckScope(stale, Them, [TenantRoles.Owner], ["b1"]));
        Assert.Equal(StaffChangeStatus.RecentSignInRequired, CompanyStaffRules.CheckScope(stale, Them, [TenantRoles.Owner], []));
    }

    [Fact]
    public void Nobody_changes_themselves()
    {
        Assert.Equal(StaffChangeStatus.Self, CompanyStaffRules.CheckChange(Owner, Me, [TenantRoles.Owner], [TenantRoles.Administrator]));
        Assert.Equal(StaffChangeStatus.Self, CompanyStaffRules.CheckChange(Admin, Me, [TenantRoles.Administrator], newRoles: null));
        Assert.Equal(StaffChangeStatus.Self, CompanyStaffRules.CheckChange(Owner with { MembershipId = "ab-cd" }, "AB-CD", [TenantRoles.Owner], newRoles: null));
    }

    [Fact]
    public void An_owner_before_or_after_the_change_needs_an_owner()
    {
        Assert.Equal(StaffChangeStatus.OwnersOnly, CompanyStaffRules.CheckChange(Admin, Them, [TenantRoles.Owner], newRoles: null));
        Assert.Equal(StaffChangeStatus.OwnersOnly, CompanyStaffRules.CheckChange(Admin, Them, [TenantRoles.Owner], [TenantRoles.Administrator]));
        Assert.Equal(StaffChangeStatus.OwnersOnly, CompanyStaffRules.CheckChange(Admin, Them, [TenantRoles.Accountant], [TenantRoles.Owner]));
        Assert.Equal(StaffChangeStatus.Changed, CompanyStaffRules.CheckChange(Admin, Them, [TenantRoles.Accountant], [TenantRoles.FinanceManager]));
        Assert.Equal(StaffChangeStatus.Changed, CompanyStaffRules.CheckChange(Owner, Them, [TenantRoles.Owner], newRoles: null));
    }

    [Fact]
    public void The_legacy_role_is_kept_but_never_newly_given()
    {
        Assert.DoesNotContain(TenantRoles.LegacyOperationsStaff, CompanyStaffRules.Assignable);
        Assert.Contains(TenantRoles.Owner, CompanyStaffRules.Assignable);
        Assert.False(CompanyStaffRules.AreAllowed([TenantRoles.LegacyOperationsStaff], [TenantRoles.Accountant]));
        Assert.True(CompanyStaffRules.AreAllowed([TenantRoles.LegacyOperationsStaff, TenantRoles.Accountant], [TenantRoles.LegacyOperationsStaff]));
        Assert.False(CompanyStaffRules.AreAllowed(["platform_owner"], []));
    }

    [Fact]
    public void An_invitation_has_an_email_in_lower_case_and_a_role_that_can_be_given()
    {
        var (email, role, issues) = CompanyStaffRequest.ReadInvite(Parse("""{"email":" Agent@Example.TEST ","role_key":"reservation_agent"}"""));
        Assert.Empty(issues);
        Assert.Equal("agent@example.test", email);
        Assert.Equal(TenantRoles.ReservationAgent, role);

        Assert.NotEmpty(CompanyStaffRequest.ReadInvite(Parse("""{"email":"not an email","role_key":"reservation_agent"}""")).Issues);
        Assert.NotEmpty(CompanyStaffRequest.ReadInvite(Parse("""{"email":"a@example.test","role_key":"operations_staff_legacy"}""")).Issues);
        Assert.NotEmpty(CompanyStaffRequest.ReadInvite(Parse("""{"email":"a@example.test"}""")).Issues);
    }

    [Fact]
    public void Roles_are_a_list_without_repeats()
    {
        var (roles, error) = CompanyStaffRequest.ReadRoles(Parse("""{"role_keys":["accountant","fleet_manager","accountant"]}"""));
        Assert.Null(error);
        Assert.Equal(new[] { TenantRoles.Accountant, TenantRoles.FleetManager }, roles);
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"role_keys":[]}""")]
    [InlineData("""{"role_keys":"accountant"}""")]
    [InlineData("""{"role_keys":[1]}""")]
    [InlineData("""{"role_keys":[""]}""")]
    public void Roles_must_be_a_list_of_one_or_more_keys(string body) =>
        Assert.Equal(CompanyStaffRequest.RolesMessage, CompanyStaffRequest.ReadRoles(Parse(body)).Error);

    [Theory]
    [InlineData("""{"status":"active"}""", "active")]
    [InlineData("""{"status":"suspended"}""", "suspended")]
    [InlineData("""{"status":"removed"}""", "removed")]
    [InlineData("""{"status":"invited"}""", null)]
    [InlineData("""{"status":"Active"}""", null)]
    [InlineData("""{}""", null)]
    public void A_status_is_active_suspended_or_removed(string body, string? expected) =>
        Assert.Equal(expected, CompanyStaffRequest.ReadStatus(Parse(body)).Status);

    [Fact]
    public void Owners_are_never_scoped_and_the_change_rules_still_apply()
    {
        Assert.Equal(StaffChangeStatus.Changed, CompanyStaffRules.CheckScope(Admin, Them, [TenantRoles.ReservationAgent], ["b1"]));
        Assert.Equal(StaffChangeStatus.OwnerUnscoped, CompanyStaffRules.CheckScope(Owner, Them, [TenantRoles.Owner], ["b1"]));
        Assert.Equal(StaffChangeStatus.Changed, CompanyStaffRules.CheckScope(Owner, Them, [TenantRoles.Owner], []));
        Assert.Equal(StaffChangeStatus.OwnersOnly, CompanyStaffRules.CheckScope(Admin, Them, [TenantRoles.Owner], []));
        Assert.Equal(StaffChangeStatus.Self, CompanyStaffRules.CheckScope(Admin, Me, [TenantRoles.Administrator], []));
    }

    [Fact]
    public void Branches_are_a_list_without_repeats_and_may_be_empty()
    {
        var (ids, error) = CompanyStaffRequest.ReadBranches(Parse("""{"branch_ids":["b1","B1","b2"]}"""));
        Assert.Null(error);
        Assert.Equal(TwoBranches, ids);
        Assert.Empty(CompanyStaffRequest.ReadBranches(Parse("""{"branch_ids":[]}""")).BranchIds!);
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"branch_ids":"b1"}""")]
    [InlineData("""{"branch_ids":[1]}""")]
    [InlineData("""{"branch_ids":[""]}""")]
    [InlineData("""{"branch_ids":["0123456789012345678901234567890123456"]}""")]
    public void Branches_must_be_a_list_of_ids(string body) =>
        Assert.Equal(CompanyStaffRequest.BranchesMessage, CompanyStaffRequest.ReadBranches(Parse(body)).Error);

    [Fact]
    public void No_rows_or_an_owner_means_the_whole_company()
    {
        Assert.Null(BranchScopes.Effective([TenantRoles.ReservationAgent], []));
        Assert.Null(BranchScopes.Effective([TenantRoles.Owner, TenantRoles.ReservationAgent], ["b1"]));
        Assert.Equal(SortedBranches, BranchScopes.Effective([TenantRoles.ReservationAgent], ["b", "a"]));
    }

    [Fact]
    public void A_booking_is_in_scope_when_picked_up_or_returned_at_one_of_the_branches()
    {
        Assert.True(BranchScopes.Covers(null, "x", "y"));
        Assert.True(BranchScopes.Covers(["b1"], "B1", "y"));
        Assert.True(BranchScopes.Covers(["b1"], "x", "b1"));
        Assert.False(BranchScopes.Covers(["b1"], "x", "y"));
        Assert.False(BranchScopes.Covers(["b1"], null, null));
    }

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement;
}
