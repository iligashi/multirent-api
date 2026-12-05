using System.Text.Json;
using NexoraRent.Core.Validation;

namespace NexoraRent.Core.Tenancy;

/// <summary>
/// A member of the company's staff as the staff page shows them (ADR 17), with the branches they
/// are limited to (ADR 18): empty for the whole company.
/// </summary>
public sealed record StaffMember(
    string MembershipId, string UserId, string Email, string? FirstName, string? LastName, string Status, IReadOnlyList<string> Roles,
    IReadOnlyList<string> BranchIds);

/// <summary>
/// An open invitation: not accepted, not revoked, not expired. <see cref="BranchIds"/> are the
/// branches whoever accepts is limited to (ADR 23); empty for the whole company.
/// </summary>
public sealed record StaffInvitation(string Id, string Email, string RoleKey, DateTime ExpiresAt, IReadOnlyList<string> BranchIds);

public sealed record CompanyStaffList(IReadOnlyList<StaffMember> Members, IReadOnlyList<StaffInvitation> Invitations);

/// <summary>
/// Who is making a change: their membership, whether they may manage owners, and whether they
/// signed in recently (ADR 19), which every change touching an owner needs. With
/// <paramref name="BranchTeam"/> the change goes through the team routes (ADR 23) and may touch only
/// the actor's branch team, as read under the company lock.
/// </summary>
public sealed record StaffActor(string? MembershipId, bool ManagesOwners, bool SignedInRecently = false, bool BranchTeam = false);

/// <summary>
/// A branch manager's team (ADR 23): the branches they work in (the whole company's when they are
/// not limited) and the roles they may give. A member is on the team when they are limited to some
/// of those branches and hold only roles the manager may give; anyone else is not theirs to see or change.
/// </summary>
public sealed record BranchTeam(string? MembershipId, IReadOnlyList<string> BranchIds, IReadOnlyList<string> GrantableRoles)
{
    /// <summary>Permissions a branch manager never hands on: running staff, billing and the support-session log.</summary>
    public static IReadOnlyList<string> Reserved { get; } =
        [Permissions.StaffManage, Permissions.StaffOwnersManage, Permissions.StaffBranchManage, Permissions.BillingManage, Permissions.BillingView, Permissions.SupportSessionsView];

    /// <summary>The team of someone with <paramref name="permissions"/> working in <paramref name="branchIds"/>.</summary>
    public static BranchTeam For(string? membershipId, IReadOnlySet<string> permissions, IReadOnlyList<string> branchIds)
    {
        ArgumentNullException.ThrowIfNull(permissions);
        ArgumentNullException.ThrowIfNull(branchIds);
        return new BranchTeam(membershipId, branchIds, Grantable(permissions));
    }

    /// <summary>
    /// The roles that grant nothing the manager lacks and nothing reserved: never owner, administrator
    /// or another branch manager.
    /// </summary>
    public static IReadOnlyList<string> Grantable(IReadOnlySet<string> permissions)
    {
        ArgumentNullException.ThrowIfNull(permissions);
        return CompanyStaffRules.Assignable
            .Where(role => RolePermissions.For([role]) is var granted && !granted.Overlaps(Reserved) && granted.IsSubsetOf(permissions))
            .ToList();
    }

    /// <summary>Some branches, every one of them the manager's.</summary>
    public bool Covers(IReadOnlyCollection<string> branchIds)
    {
        ArgumentNullException.ThrowIfNull(branchIds);
        return branchIds.Count > 0 && branchIds.All(id => BranchIds.Contains(id, StringComparer.OrdinalIgnoreCase));
    }

    public bool MayGive(IReadOnlyCollection<string> roleKeys)
    {
        ArgumentNullException.ThrowIfNull(roleKeys);
        return roleKeys.All(role => GrantableRoles.Contains(role, StringComparer.Ordinal));
    }

    /// <summary>On the team: not the manager, limited to some of their branches, and holding only roles they may give.</summary>
    public bool Includes(StaffMember member)
    {
        ArgumentNullException.ThrowIfNull(member);
        return !string.Equals(member.MembershipId, MembershipId, StringComparison.OrdinalIgnoreCase) && Covers(member.BranchIds) && MayGive(member.Roles);
    }

    /// <summary>An invitation of the team: to some of the manager's branches, with a role they may give.</summary>
    public bool Includes(StaffInvitation invitation)
    {
        ArgumentNullException.ThrowIfNull(invitation);
        return Covers(invitation.BranchIds) && MayGive([invitation.RoleKey]);
    }
}

public enum StaffChangeStatus
{
    Changed,
    NotFound,

    /// <summary>The change touches an owner and the actor is not one.</summary>
    OwnersOnly,

    /// <summary>The actor tried to change their own roles or status.</summary>
    Self,

    /// <summary>The email is already an active or suspended member.</summary>
    AlreadyMember,

    /// <summary>The email belongs to someone with a platform role (ADR 9).</summary>
    PlatformStaff,

    /// <summary>A role that may not be given (see <see cref="CompanyStaffRules.AreAllowed"/>).</summary>
    RoleNotAllowed,

    /// <summary>Branches were set on an owner, who always works across the whole company (ADR 18).</summary>
    OwnerUnscoped,

    /// <summary>A branch id that is not one of the company's branches.</summary>
    BranchNotFound,

    /// <summary>The change touches an owner and the actor has not signed in recently (ADR 19).</summary>
    RecentSignInRequired,

    /// <summary>A branch team change that names no branch, or a branch that is not the manager's (ADR 23).</summary>
    BranchesRequired,

    /// <summary>The email has an open invitation that is not the branch manager's to replace (ADR 23).</summary>
    InvitedElsewhere,

    /// <summary>The actor no longer runs a branch team (their role changed since the request began).</summary>
    NoTeam,
}

public sealed record StaffInvite(StaffChangeStatus Status, StaffInvitation? Invitation = null);

public sealed record StaffChange(StaffChangeStatus Status, StaffMember? Member = null);

public interface ICompanyStaffRepository
{
    Task<CompanyStaffList> ListAsync(string tenantId, CancellationToken cancellationToken);

    /// <summary>
    /// The actor's branch team and its open invitations (ADR 23), with the branches and roles they
    /// work with; null when the actor no longer runs a team.
    /// </summary>
    Task<(CompanyStaffList List, BranchTeam Team)?> ListTeamAsync(string tenantId, StaffActor actor, CancellationToken cancellationToken);

    /// <summary>
    /// Revokes the open invitations to <paramref name="email"/> and creates a new one, limited to
    /// <paramref name="branchIds"/> (empty for the whole company).
    /// </summary>
    Task<StaffInvite> InviteAsync(
        string tenantId, StaffActor actor, string invitedByUserId, string email, string roleKey, IReadOnlyList<string> branchIds, string tokenHash,
        CancellationToken cancellationToken);

    Task<StaffChangeStatus> RevokeInvitationAsync(string tenantId, StaffActor actor, string invitationId, CancellationToken cancellationToken);

    Task<StaffChange> SetRolesAsync(string tenantId, StaffActor actor, string membershipId, IReadOnlyList<string> roleKeys, CancellationToken cancellationToken);

    Task<StaffChange> SetStatusAsync(string tenantId, StaffActor actor, string membershipId, string status, CancellationToken cancellationToken);

    /// <summary>Replaces the member's branch scope (ADR 18); an empty list gives back the whole company.</summary>
    Task<StaffChange> SetBranchesAsync(string tenantId, StaffActor actor, string membershipId, IReadOnlyList<string> branchIds, CancellationToken cancellationToken);
}

/// <summary>The rules of ADR 17, apart from the database so they can be tested as a table.</summary>
public static class CompanyStaffRules
{
    public const string Active = "active";
    public const string Suspended = "suspended";
    public const string Removed = "removed";

    public static IReadOnlyList<string> Statuses { get; } = [Active, Suspended, Removed];

    /// <summary>The roles that may be given now: every standard role but the legacy one.</summary>
    public static IReadOnlyList<string> Assignable { get; } =
        RolePermissions.Roles.Where(role => role != TenantRoles.LegacyOperationsStaff).Order(StringComparer.Ordinal).ToList();

    /// <summary>Whether <paramref name="actor"/> may give <paramref name="roleKey"/> in an invitation, or revoke one that gives it.</summary>
    public static StaffChangeStatus CheckInvitation(StaffActor actor, string roleKey)
    {
        ArgumentNullException.ThrowIfNull(actor);
        return CheckOwner(actor, roleKey == TenantRoles.Owner);
    }

    /// <summary>
    /// A change that touches an owner needs <c>staff.owners.manage</c> (ADR 17) and a recent sign-in
    /// (ADR 19); any other passes.
    /// </summary>
    public static StaffChangeStatus CheckOwner(StaffActor actor, bool touchesOwner)
    {
        ArgumentNullException.ThrowIfNull(actor);
        return !touchesOwner ? StaffChangeStatus.Changed
            : !actor.ManagesOwners ? StaffChangeStatus.OwnersOnly
            : !actor.SignedInRecently ? StaffChangeStatus.RecentSignInRequired
            : StaffChangeStatus.Changed;
    }

    /// <summary>
    /// Whether <paramref name="actor"/> may change the member: never themselves, and an owner (before
    /// or after the change) only with <c>staff.owners.manage</c> and a recent sign-in.
    /// </summary>
    public static StaffChangeStatus CheckChange(StaffActor actor, string membershipId, IReadOnlyCollection<string> currentRoles, IReadOnlyCollection<string>? newRoles)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(currentRoles);
        // Ids are compared as MySQL compares them (case-insensitive), so a re-cased id is still yourself.
        if (string.Equals(actor.MembershipId, membershipId, StringComparison.OrdinalIgnoreCase))
        {
            return StaffChangeStatus.Self;
        }

        return CheckOwner(actor, currentRoles.Contains(TenantRoles.Owner) || newRoles?.Contains(TenantRoles.Owner) == true);
    }

    /// <summary>
    /// Whether <paramref name="actor"/> may set the member's branches: the rules of
    /// <see cref="CheckChange"/>, and never branches on an owner (ADR 18).
    /// </summary>
    public static StaffChangeStatus CheckScope(StaffActor actor, string membershipId, IReadOnlyCollection<string> currentRoles, IReadOnlyCollection<string> branchIds)
    {
        ArgumentNullException.ThrowIfNull(branchIds);
        ArgumentNullException.ThrowIfNull(currentRoles);
        // Branches on an owner are refused whoever asks, before asking anyone to sign in again for them.
        var status = CheckChange(actor with { SignedInRecently = true }, membershipId, currentRoles, newRoles: null);
        if (status != StaffChangeStatus.Changed)
        {
            return status;
        }

        return branchIds.Count > 0 && currentRoles.Contains(TenantRoles.Owner)
            ? StaffChangeStatus.OwnerUnscoped
            : CheckChange(actor, membershipId, currentRoles, newRoles: null);
    }

    /// <summary>
    /// The roles requested may be given: standard keys, and the legacy role only when the member
    /// already has it.
    /// </summary>
    public static bool AreAllowed(IReadOnlyCollection<string> roleKeys, IReadOnlyCollection<string> currentRoles)
    {
        ArgumentNullException.ThrowIfNull(roleKeys);
        ArgumentNullException.ThrowIfNull(currentRoles);
        return roleKeys.All(role => Assignable.Contains(role, StringComparer.Ordinal)
            || (role == TenantRoles.LegacyOperationsStaff && currentRoles.Contains(role)));
    }
}

/// <summary>The bodies of the staff routes.</summary>
public static class CompanyStaffRequest
{
    public const int MaxRoles = 20;
    public const string RolesMessage = "role_keys must be a list of 1 to 20 role keys";
    public const string StatusMessage = "status must be one of active, suspended or removed";
    public const int MaxBranches = 100;
    public const string BranchesMessage = "branch_ids must be a list of up to 100 branch ids";

    private static readonly StringRules Email = new() { Trim = true, MaxLength = 255, Format = StringFormat.Email };

    public static (string? Email, string? RoleKey, IReadOnlyList<ValidationIssue> Issues) ReadInvite(JsonElement body)
    {
        var v = new JsonValidator();
        var email = v.ReadString(body, "email", Email);
        var role = v.ReadString(body, "role_key", new StringRules
        {
            Trim = true,
            Refine = key => CompanyStaffRules.Assignable.Contains(key, StringComparer.Ordinal),
            RefineMessage = $"role_key must be one of {string.Join(", ", CompanyStaffRules.Assignable)}",
        });
        return v.IsValid ? (email!.ToLowerInvariant(), role, v.Issues) : (null, null, v.Issues);
    }

    /// <summary>The invitation's <c>branch_ids</c>: empty when left out (the whole company), null when malformed.</summary>
    public static (IReadOnlyList<string>? BranchIds, string? Error) ReadInviteBranches(JsonElement body) =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty("branch_ids", out _) ? ReadBranches(body) : ([], null);

    /// <summary>One to <see cref="MaxRoles"/> role keys, distinct; whether each may be given is checked against the member.</summary>
    public static (IReadOnlyList<string>? RoleKeys, string? Error) ReadRoles(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object
            || !body.TryGetProperty("role_keys", out var list)
            || list.ValueKind != JsonValueKind.Array
            || list.GetArrayLength() is 0 or > MaxRoles)
        {
            return (null, RolesMessage);
        }

        var keys = new List<string>();
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 and <= 64 } key)
            {
                return (null, RolesMessage);
            }

            if (!keys.Contains(key, StringComparer.Ordinal))
            {
                keys.Add(key);
            }
        }

        return (keys, null);
    }

    /// <summary>Up to <see cref="MaxBranches"/> branch ids, distinct; an empty list is the whole company.</summary>
    public static (IReadOnlyList<string>? BranchIds, string? Error) ReadBranches(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object
            || !body.TryGetProperty("branch_ids", out var list)
            || list.ValueKind != JsonValueKind.Array
            || list.GetArrayLength() > MaxBranches)
        {
            return (null, BranchesMessage);
        }

        var ids = new List<string>();
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 and <= 36 } id)
            {
                return (null, BranchesMessage);
            }

            // Ids are compared as MySQL compares them.
            if (!ids.Contains(id, StringComparer.OrdinalIgnoreCase))
            {
                ids.Add(id);
            }
        }

        return (ids, null);
    }

    public static (string? Status, string? Error) ReadStatus(JsonElement body) =>
        body.ValueKind == JsonValueKind.Object
        && body.TryGetProperty("status", out var value)
        && value.ValueKind == JsonValueKind.String
        && CompanyStaffRules.Statuses.Contains(value.GetString()!, StringComparer.Ordinal)
            ? (value.GetString(), null)
            : (null, StatusMessage);
}
