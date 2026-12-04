using System.Text.Json;
using NexoraRent.Core.Validation;

namespace NexoraRent.Core.Tenancy;

/// <summary>A member of the company's staff as the staff page shows them (ADR 17).</summary>
public sealed record StaffMember(
    string MembershipId, string UserId, string Email, string? FirstName, string? LastName, string Status, IReadOnlyList<string> Roles);

/// <summary>An open invitation: not accepted, not revoked, not expired.</summary>
public sealed record StaffInvitation(string Id, string Email, string RoleKey, DateTime ExpiresAt);

public sealed record CompanyStaffList(IReadOnlyList<StaffMember> Members, IReadOnlyList<StaffInvitation> Invitations);

/// <summary>Who is making a change: their membership and whether they may manage owners.</summary>
public sealed record StaffActor(string? MembershipId, bool ManagesOwners);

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
}

public sealed record StaffInvite(StaffChangeStatus Status, StaffInvitation? Invitation = null);

public sealed record StaffChange(StaffChangeStatus Status, StaffMember? Member = null);

public interface ICompanyStaffRepository
{
    Task<CompanyStaffList> ListAsync(string tenantId, CancellationToken cancellationToken);

    /// <summary>Revokes the open invitations to <paramref name="email"/> and creates a new one.</summary>
    Task<StaffInvite> InviteAsync(
        string tenantId, StaffActor actor, string invitedByUserId, string email, string roleKey, string tokenHash, CancellationToken cancellationToken);

    Task<StaffChangeStatus> RevokeInvitationAsync(string tenantId, StaffActor actor, string invitationId, CancellationToken cancellationToken);

    Task<StaffChange> SetRolesAsync(string tenantId, StaffActor actor, string membershipId, IReadOnlyList<string> roleKeys, CancellationToken cancellationToken);

    Task<StaffChange> SetStatusAsync(string tenantId, StaffActor actor, string membershipId, string status, CancellationToken cancellationToken);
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
        return roleKey == TenantRoles.Owner && !actor.ManagesOwners ? StaffChangeStatus.OwnersOnly : StaffChangeStatus.Changed;
    }

    /// <summary>
    /// Whether <paramref name="actor"/> may change the member: never themselves, and an owner (before
    /// or after the change) only with <c>staff.owners.manage</c>.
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

        var touchesOwner = currentRoles.Contains(TenantRoles.Owner) || newRoles?.Contains(TenantRoles.Owner) == true;
        return touchesOwner && !actor.ManagesOwners ? StaffChangeStatus.OwnersOnly : StaffChangeStatus.Changed;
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

    public static (string? Status, string? Error) ReadStatus(JsonElement body) =>
        body.ValueKind == JsonValueKind.Object
        && body.TryGetProperty("status", out var value)
        && value.ValueKind == JsonValueKind.String
        && CompanyStaffRules.Statuses.Contains(value.GetString()!, StringComparer.Ordinal)
            ? (value.GetString(), null)
            : (null, StatusMessage);
}
