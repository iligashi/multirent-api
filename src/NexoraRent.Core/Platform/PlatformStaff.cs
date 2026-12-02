using System.Text.Json;
using NexoraRent.Core.Validation;

namespace NexoraRent.Core.Platform;

/// <summary>One platform role a person holds, and who granted it.</summary>
public sealed record PlatformRoleGrant(string RoleKey, DateTime GrantedAt, string? GrantedByEmail);

/// <summary>A person with at least one platform role.</summary>
public sealed record PlatformStaffMember(
    string UserId,
    string Email,
    string? FirstName,
    string? LastName,
    bool MfaEnabled,
    IReadOnlyList<PlatformRoleGrant> Roles);

/// <summary>A grant asked for by a platform owner (ADR 9): to an existing staff account, with a reason.</summary>
public sealed record PlatformRoleGrantInput(string Email, string RoleKey, string Reason);

/// <summary>A revocation asked for by a platform owner, with a reason.</summary>
public sealed record PlatformRoleRevokeInput(string RoleKey, string Reason);

public enum PlatformGrantStatus
{
    Granted,

    /// <summary>No account with that email works for an open company or the platform; a customer gets the same answer.</summary>
    NotStaff,

    /// <summary>The account has no second factor, and every platform route needs one (ADR 10).</summary>
    MfaNotEnabled,

    AlreadyGranted,

    /// <summary>Nobody changes their own platform roles: no self-escalation, no locking oneself out.</summary>
    Self,
}

public sealed record PlatformGrant(PlatformGrantStatus Status, string? UserId = null);

public enum PlatformRevokeStatus
{
    Revoked,
    NotGranted,
    Self,

    /// <summary>The last <c>platform_owner</c> cannot be revoked (ADR 9).</summary>
    LastOwner,
}

public sealed record PlatformRevoke(PlatformRevokeStatus Status, int EndedSupportSessions = 0);

/// <summary>Platform role grants and revocations (ADR 9), each written with its audit row in one transaction.</summary>
public interface IPlatformStaffAdminRepository
{
    Task<IReadOnlyList<PlatformStaffMember>> ListAsync(CancellationToken cancellationToken);

    Task<PlatformGrant> GrantAsync(PlatformActor actor, PlatformRoleGrantInput input, CancellationToken cancellationToken);

    /// <summary>Revokes the role and ends the person's open support sessions that the remaining roles no longer allow.</summary>
    Task<PlatformRevoke> RevokeAsync(PlatformActor actor, string userId, PlatformRoleRevokeInput input, CancellationToken cancellationToken);
}

/// <summary>The audit actions of platform role changes; the <c>grant-platform-owner</c> command writes <see cref="Grant"/> too.</summary>
public static class PlatformStaffAudit
{
    public const string Grant = "platform_staff.grant";
    public const string Revoke = "platform_staff.revoke";
}

public static class PlatformStaffRequest
{
    private static readonly StringRules Email = new() { Trim = true, MaxLength = 255, Format = StringFormat.Email };
    private static readonly StringRules Reason = new() { Trim = true, MinLength = 3, MaxLength = 500 };

    public static (PlatformRoleGrantInput? Input, IReadOnlyList<ValidationIssue> Issues) ReadGrant(JsonElement body)
    {
        var v = new JsonValidator();
        var email = v.ReadString(body, "email", Email);
        var role = ReadRole(v, body);
        var reason = v.ReadString(body, "reason", Reason);
        return v.IsValid ? (new PlatformRoleGrantInput(email!.ToLowerInvariant(), role!, reason!), v.Issues) : (null, v.Issues);
    }

    public static (PlatformRoleRevokeInput? Input, IReadOnlyList<ValidationIssue> Issues) ReadRevoke(JsonElement body)
    {
        var v = new JsonValidator();
        var role = ReadRole(v, body);
        var reason = v.ReadString(body, "reason", Reason);
        return v.IsValid ? (new PlatformRoleRevokeInput(role!, reason!), v.Issues) : (null, v.Issues);
    }

    private static string? ReadRole(JsonValidator v, JsonElement body)
    {
        if (!body.TryGetProperty("role_key", out _))
        {
            v.AddIssue("role_key", "Invalid input: expected string, received undefined");
            return null;
        }

        return v.ReadOptionalEnum(body, "role_key", PlatformRoles.Roles.ToList());
    }
}
