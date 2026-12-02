using System.Globalization;
using System.Text.Json;
using NexoraRent.Core.Validation;

namespace NexoraRent.Core.Platform;

/// <summary>
/// Whether the requests made inside support sessions (<c>support_session.request</c>, one per
/// request) are listed. They outnumber every other event, so by default they are only listed
/// when a single session is asked for.
/// </summary>
public enum AuditRequests
{
    Exclude,
    Include,
    Only,
}

/// <summary>A filtered, paged read of <c>platform_audit_events</c> (docs/adr/0009-platform-administration-and-support-access.md).</summary>
public sealed record AuditQuery(
    string? TenantId,
    string? ActorUserId,
    string? Action,
    string? SupportSessionId,
    DateTime? FromUtc,
    DateTime? ToUtcExclusive,
    AuditRequests Requests,
    Paging Paging)
{
    public const string RequestAction = "support_session.request";
    public const int DefaultLimit = 50;
    private const int MaxActionLength = 120;

    /// <summary>
    /// Reads the query string. Ids must be UUIDs and dates <c>yyyy-MM-dd</c> (UTC days, <c>to</c>
    /// included); anything else is a validation error rather than silently ignored, so a typo
    /// never shows an unfiltered log as if it were filtered.
    /// </summary>
    public static (AuditQuery? Query, IReadOnlyList<ValidationIssue> Issues) FromRaw(
        string? tenantId, string? actorUserId, string? action, string? supportSessionId,
        string? from, string? to, string? requests, string? page, string? limit)
    {
        var issues = new List<ValidationIssue>();
        var tenant = Id(tenantId, "tenant_id", issues);
        var actor = Id(actorUserId, "actor_user_id", issues);
        var session = Id(supportSessionId, "support_session_id", issues);
        var fromDate = Day(from, "from", issues);
        var toDate = Day(to, "to", issues);

        var actionValue = string.IsNullOrWhiteSpace(action) ? null : action.Trim();
        if (actionValue is { Length: > MaxActionLength })
        {
            issues.Add(new ValidationIssue("action", $"At most {MaxActionLength} characters"));
        }

        AuditRequests mode = session is null ? AuditRequests.Exclude : AuditRequests.Include;
        switch (string.IsNullOrWhiteSpace(requests) ? null : requests.Trim())
        {
            case null:
                break;
            case "exclude":
                mode = AuditRequests.Exclude;
                break;
            case "include":
                mode = AuditRequests.Include;
                break;
            case "only":
                mode = AuditRequests.Only;
                break;
            default:
                issues.Add(new ValidationIssue("requests", "Must be exclude, include or only"));
                break;
        }

        if (fromDate is { } start && toDate is { } end && end < start)
        {
            issues.Add(new ValidationIssue("to", "Must not be before from"));
        }

        if (issues.Count > 0)
        {
            return (null, issues);
        }

        return (new AuditQuery(
            tenant, actor, actionValue, session,
            fromDate?.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
            toDate?.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
            mode,
            Paging.FromRaw(page, limit, DefaultLimit)), issues);
    }

    private static string? Id(string? value, string field, List<ValidationIssue> issues)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (Guid.TryParse(value.Trim(), out var id))
        {
            return id.ToString();
        }

        issues.Add(new ValidationIssue(field, "Must be a UUID"));
        return null;
    }

    private static DateOnly? Day(string? value, string field, List<ValidationIssue> issues)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (DateOnly.TryParseExact(value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            return day;
        }

        issues.Add(new ValidationIssue(field, "Must be a date (yyyy-MM-dd)"));
        return null;
    }
}

/// <summary>Who did it: a user, or null for the command line (<c>grant-platform-owner</c>) or a deleted user.</summary>
public sealed record AuditActor(string Id, string Email, string? Name);

/// <summary>The company an event is about, when it is about one.</summary>
public sealed record AuditCompany(string Id, string Slug, string Name);

/// <summary>One <c>platform_audit_events</c> row, with its actor and company resolved.</summary>
public sealed record PlatformAuditEvent(
    long Id,
    DateTime CreatedAt,
    string Action,
    AuditActor? Actor,
    AuditCompany? Tenant,
    string? TargetId,
    string? SupportSessionId,
    string? RequestId,
    string? Method,
    string? Path,
    int? StatusCode,
    string? Reason,
    JsonElement? ChangeSummary);

/// <summary>What the audit log can be filtered by: the actions and the people that appear in it.</summary>
public sealed record AuditFilters(IReadOnlyList<string> Actions, IReadOnlyList<AuditActor> Actors);

public interface IPlatformAuditRepository
{
    /// <summary>Newest first, with the total that matches the filters.</summary>
    Task<(IReadOnlyList<PlatformAuditEvent> Events, int Total)> ListAsync(AuditQuery query, CancellationToken cancellationToken);

    Task<AuditFilters> FiltersAsync(CancellationToken cancellationToken);
}
