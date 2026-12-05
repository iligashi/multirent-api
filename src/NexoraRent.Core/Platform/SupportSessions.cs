using System.Text.Json;
using NexoraRent.Core.Tenancy;
using NexoraRent.Core.Validation;

namespace NexoraRent.Core.Platform;

/// <summary>
/// Support sessions (docs/adr/0009-platform-administration-and-support-access.md): the only way
/// platform staff see a company's data. A session is for one company, has a reason and a mode, and
/// lasts at most <see cref="MaxMinutes"/>; it is never extended.
/// </summary>
public static class SupportSessions
{
    public const string Read = "read";
    public const string Write = "write";

    /// <summary>The request header that names the session on <c>/api/v1/admin/*</c>, in place of <c>X-Tenant-Id</c>.</summary>
    public const string Header = "X-Support-Session";

    public const int MaxMinutes = 60;
    public const int DefaultMinutes = 30;

    public static IReadOnlyList<string> Modes { get; } = [Read, Write];

    /// <summary>The platform permission that opens a session in <paramref name="mode"/>.</summary>
    public static string PermissionFor(string mode) =>
        mode == Write ? PlatformPermissions.SupportWrite : PlatformPermissions.SupportRead;

    /// <summary>
    /// What a session may do in its company. <c>read</c>: every <c>.read</c> permission of the
    /// administrator role. <c>write</c>: the administrator role without staff and role management.
    /// Neither sees the company's list of support sessions. Refunds and exports, which ADR 9 also
    /// keeps out of write sessions, have no permission of their own yet.
    /// </summary>
    public static IReadOnlySet<string> PermissionsFor(string mode) => mode switch
    {
        Read => ReadPermissions,
        Write => WritePermissions,
        _ => EmptyPermissions,
    };

    private static readonly HashSet<string> EmptyPermissions = new(StringComparer.Ordinal);

    // Every .read permission of the administrator except driver documents: a read-only session is
    // for looking around a company, and licences and identity documents are not part of that (ADR 12).
    private static readonly HashSet<string> ReadPermissions = new(
        RolePermissions.For([TenantRoles.Administrator])
            .Where(permission => permission.EndsWith(".read", StringComparison.Ordinal) && permission != Permissions.CustomerDocumentsRead),
        StringComparer.Ordinal);

    private static readonly HashSet<string> WritePermissions = new(
        RolePermissions.For([TenantRoles.Administrator])
            .Except([Permissions.StaffManage, Permissions.StaffOwnersManage, Permissions.StaffBranchManage, Permissions.SupportSessionsView, Permissions.BillingView]),
        StringComparer.Ordinal);
}

/// <summary>What a platform user asks for when opening a session.</summary>
public sealed record NewSupportSession(string Mode, string Reason, string? TicketRef, int Minutes);

/// <summary>A session as the platform user who opened it sees it.</summary>
public sealed record SupportSession(
    string Id, string TenantId, string TenantName, string TenantSlug, string Mode, string Reason, string? TicketRef,
    DateTime StartedAt, DateTime ExpiresAt, DateTime? EndedAt);

/// <summary>A session as the company sees it: who from the platform, why, when, how many requests.</summary>
public sealed record CompanySupportSession(
    string Id, string? ActorEmail, string? ActorName, string Mode, string Reason, string? TicketRef,
    DateTime StartedAt, DateTime ExpiresAt, DateTime? EndedAt, int RequestCount);

/// <summary>An open, unexpired session of the caller, as the staff access filter needs it.</summary>
public sealed record OpenSupportSession(string Id, string TenantId, string Mode);

public enum SupportSessionOpenStatus
{
    Opened,

    /// <summary>No company has that id.</summary>
    NotFound,

    /// <summary>The company is suspended or closed: its own staff cannot work in it either.</summary>
    WrongStatus,

    /// <summary>The caller already has an open session for this company; end it first.</summary>
    AlreadyOpen,
}

public sealed record SupportSessionOpen(SupportSessionOpenStatus Status, SupportSession? Session = null, string? CompanyStatus = null);

public interface ISupportSessionRepository
{
    /// <summary>Opens a session and records <c>support_session.open</c> in the same transaction.</summary>
    Task<SupportSessionOpen> OpenAsync(PlatformActor actor, string tenantId, NewSupportSession session, CancellationToken cancellationToken);

    /// <summary>Ends the caller's own open session and records <c>support_session.end</c>; false when there is none.</summary>
    Task<bool> EndAsync(PlatformActor actor, string sessionId, CancellationToken cancellationToken);

    /// <summary>The caller's sessions that are open now, newest first.</summary>
    Task<IReadOnlyList<SupportSession>> ListOpenAsync(string userId, CancellationToken cancellationToken);

    /// <summary>
    /// The caller's session if it is open and unexpired and its company is open (trial or active).
    /// Read on every request, so an ended or expired session stops working at once.
    /// </summary>
    Task<OpenSupportSession?> FindOpenAsync(string sessionId, string userId, CancellationToken cancellationToken);

    /// <summary>Records one request made in a session, before it runs; returns the event id whose status is set afterwards.</summary>
    Task<long> RecordRequestAsync(OpenSupportSession session, string userId, string requestId, string method, string path, CancellationToken cancellationToken);

    /// <summary>Sets the response status of a recorded request.</summary>
    Task SetRequestStatusAsync(long eventId, int statusCode, CancellationToken cancellationToken);

    /// <summary>One page of the sessions on a company, newest first, for its owner, with the total.</summary>
    Task<(IReadOnlyList<CompanySupportSession> Sessions, int Total)> ListForCompanyAsync(string tenantId, Paging paging, CancellationToken cancellationToken);
}

/// <summary>Reads the body of a request to open a session.</summary>
public static class SupportSessionRequest
{
    private static readonly StringRules Reason = new() { Trim = true, MinLength = 3, MaxLength = 500 };
    private static readonly StringRules TicketRef = new() { Required = false, Trim = true, MinLength = 1, MaxLength = 100 };

    public static (NewSupportSession? Session, IReadOnlyList<ValidationIssue> Issues) ReadNew(JsonElement body)
    {
        var v = new JsonValidator();
        var mode = v.ReadOptionalEnum(body, "mode", SupportSessions.Modes);
        var reason = v.ReadString(body, "reason", Reason);
        var ticket = v.ReadString(body, "ticket_ref", TicketRef);
        var minutes = v.ReadInteger(body, "minutes", 1, SupportSessions.MaxMinutes, required: false);

        return v.IsValid
            ? (new NewSupportSession(mode ?? SupportSessions.Read, reason!, string.IsNullOrEmpty(ticket) ? null : ticket, minutes ?? SupportSessions.DefaultMinutes), v.Issues)
            : (null, v.Issues);
    }
}
