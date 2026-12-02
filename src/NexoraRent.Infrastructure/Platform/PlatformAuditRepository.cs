using System.Text.Json;
using Dapper;
using NexoraRent.Core.Platform;
using NexoraRent.Infrastructure.Data;

namespace NexoraRent.Infrastructure.Platform;

/// <summary>
/// Reads <c>platform_audit_events</c> for the platform audit viewer. Only fixed conditions are
/// added to the SQL; every value is a parameter.
/// </summary>
public sealed class PlatformAuditRepository(MySqlConnectionFactory connections) : IPlatformAuditRepository
{
    public async Task<(IReadOnlyList<PlatformAuditEvent> Events, int Total)> ListAsync(AuditQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var conditions = new List<string>();
        var parameters = new DynamicParameters();
        Add(conditions, parameters, "e.target_tenant_id = @tenantId", "tenantId", query.TenantId);
        Add(conditions, parameters, "e.actor_user_id = @actorUserId", "actorUserId", query.ActorUserId);
        Add(conditions, parameters, "e.action = @action", "action", query.Action);
        Add(conditions, parameters, "e.support_session_id = @sessionId", "sessionId", query.SupportSessionId);
        Add(conditions, parameters, "e.created_at >= @from", "from", query.FromUtc);
        Add(conditions, parameters, "e.created_at < @to", "to", query.ToUtcExclusive);
        parameters.Add("requestAction", AuditQuery.RequestAction);
        switch (query.Requests)
        {
            case AuditRequests.Exclude:
                conditions.Add("e.action <> @requestAction");
                break;
            case AuditRequests.Only:
                conditions.Add("e.action = @requestAction");
                break;
        }

        var where = conditions.Count == 0 ? string.Empty : "WHERE " + string.Join(" AND ", conditions);
        parameters.Add("limit", query.Paging.Limit);
        parameters.Add("offset", query.Paging.Offset);

        await using var connection = await connections.OpenAsync(cancellationToken);
        // created_at is a TIMESTAMP, read and compared in the session's time zone: UTC here, so the
        // dates out and the from/to filters in are UTC whatever the server's zone. MySqlConnector
        // resets the session when the connection goes back to the pool.
        await connection.ExecuteAsync(new CommandDefinition("SET time_zone = '+00:00'", cancellationToken: cancellationToken));
        var total = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            $"SELECT COUNT(*) FROM platform_audit_events e {where}", parameters, cancellationToken: cancellationToken));
        var rows = await connection.QueryAsync<EventRow>(new CommandDefinition(
            $"""
            SELECT e.id, e.created_at, e.action, e.target_id, e.support_session_id, e.request_id, e.method, e.path,
                   e.status_code, e.reason, CAST(e.change_summary AS CHAR) AS change_summary,
                   u.id AS actor_id, u.email AS actor_email,
                   TRIM(CONCAT(COALESCE(u.first_name, ''), ' ', COALESCE(u.last_name, ''))) AS actor_name,
                   t.id AS tenant_id, t.slug AS tenant_slug, t.name AS tenant_name
            FROM platform_audit_events e
            LEFT JOIN users u ON u.id = e.actor_user_id
            LEFT JOIN tenants t ON t.id = e.target_tenant_id
            {where}
            ORDER BY e.id DESC
            LIMIT @limit OFFSET @offset
            """,
            parameters, cancellationToken: cancellationToken));

        return (rows.Select(ToEvent).ToList(), total);
    }

    public async Task<AuditFilters> FiltersAsync(CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        var actions = await connection.QueryAsync<string>(new CommandDefinition(
            "SELECT DISTINCT action FROM platform_audit_events ORDER BY action", cancellationToken: cancellationToken));
        var actors = await connection.QueryAsync<(string Id, string Email, string Name)>(new CommandDefinition(
            """
            SELECT u.id, u.email, TRIM(CONCAT(COALESCE(u.first_name, ''), ' ', COALESCE(u.last_name, '')))
            FROM users u
            WHERE u.id IN (SELECT DISTINCT actor_user_id FROM platform_audit_events WHERE actor_user_id IS NOT NULL)
            ORDER BY u.email
            """,
            cancellationToken: cancellationToken));
        return new AuditFilters(
            actions.ToList(),
            actors.Select(actor => new AuditActor(actor.Id, actor.Email, string.IsNullOrEmpty(actor.Name) ? null : actor.Name)).ToList());
    }

    private static void Add(List<string> conditions, DynamicParameters parameters, string condition, string name, object? value)
    {
        if (value is null)
        {
            return;
        }

        conditions.Add(condition);
        parameters.Add(name, value);
    }

    private static PlatformAuditEvent ToEvent(EventRow row) => new(
        row.Id,
        DateTime.SpecifyKind(row.CreatedAt, DateTimeKind.Utc),
        row.Action,
        row.ActorId is null ? null : new AuditActor(row.ActorId, row.ActorEmail ?? string.Empty, string.IsNullOrEmpty(row.ActorName) ? null : row.ActorName),
        row.TenantId is null ? null : new AuditCompany(row.TenantId, row.TenantSlug ?? string.Empty, row.TenantName ?? string.Empty),
        row.TargetId,
        row.SupportSessionId,
        row.RequestId,
        row.Method,
        row.Path,
        row.StatusCode,
        row.Reason,
        Summary(row.ChangeSummary));

    // A summary that is not valid JSON (never written by this API) is left out rather than failing the page.
    private static JsonElement? Summary(string? json)
    {
        if (string.IsNullOrEmpty(json))
        {
            return null;
        }

        try
        {
            return JsonElement.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed class EventRow
    {
        public long Id { get; init; }
        public DateTime CreatedAt { get; init; }
        public string Action { get; init; } = string.Empty;
        public string? TargetId { get; init; }
        public string? SupportSessionId { get; init; }
        public string? RequestId { get; init; }
        public string? Method { get; init; }
        public string? Path { get; init; }
        public int? StatusCode { get; init; }
        public string? Reason { get; init; }
        public string? ChangeSummary { get; init; }
        public string? ActorId { get; init; }
        public string? ActorEmail { get; init; }
        public string? ActorName { get; init; }
        public string? TenantId { get; init; }
        public string? TenantSlug { get; init; }
        public string? TenantName { get; init; }
    }
}
