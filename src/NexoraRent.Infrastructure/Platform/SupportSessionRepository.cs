using System.Text.Json;
using Dapper;
using NexoraRent.Core;
using NexoraRent.Core.Platform;
using NexoraRent.Core.Tenancy;
using NexoraRent.Infrastructure.Data;

namespace NexoraRent.Infrastructure.Platform;

/// <summary>
/// Support sessions of ADR 9. Opening and ending a session record their <c>platform_audit_events</c>
/// row in the same transaction; every request made in a session gets its own row too.
/// </summary>
public sealed class SupportSessionRepository(MySqlConnectionFactory connections) : ISupportSessionRepository
{
    private const string SessionColumns = """
        s.id, s.tenant_id, t.name AS tenant_name, t.slug AS tenant_slug, s.mode, s.reason, s.ticket_ref,
        s.started_at, s.expires_at, s.ended_at
        """;

    public async Task<SupportSessionOpen> OpenAsync(PlatformActor actor, string tenantId, NewSupportSession session, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        // The company row is locked so a suspension cannot slip in between the check and the insert.
        var status = await connection.QuerySingleOrDefaultAsync<string?>(new CommandDefinition(
            "SELECT status FROM tenants WHERE id = @tenantId FOR UPDATE", new { tenantId }, transaction, cancellationToken: cancellationToken));
        if (status is null)
        {
            return new SupportSessionOpen(SupportSessionOpenStatus.NotFound);
        }

        if (status is not (TenantStatuses.Trial or TenantStatuses.Active))
        {
            return new SupportSessionOpen(SupportSessionOpenStatus.WrongStatus, CompanyStatus: status);
        }

        var open = await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT COUNT(*) FROM platform_support_sessions
            WHERE tenant_id = @tenantId AND actor_user_id = @UserId AND ended_at IS NULL AND expires_at > UTC_TIMESTAMP()
            """, new { tenantId, actor.UserId }, transaction, cancellationToken: cancellationToken));
        if (open > 0)
        {
            return new SupportSessionOpen(SupportSessionOpenStatus.AlreadyOpen, CompanyStatus: status);
        }

        var id = Guid.NewGuid().ToString();
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO platform_support_sessions (id, tenant_id, actor_user_id, mode, reason, ticket_ref, started_at, expires_at)
            VALUES (@id, @tenantId, @UserId, @Mode, @Reason, @TicketRef, UTC_TIMESTAMP(), UTC_TIMESTAMP() + INTERVAL @Minutes MINUTE)
            """,
            new { id, tenantId, actor.UserId, session.Mode, session.Reason, session.TicketRef, session.Minutes },
            transaction, cancellationToken: cancellationToken));

        await AuditAsync(connection, transaction, actor, "support_session.open", tenantId, id, session.Reason,
            new { mode = session.Mode, minutes = session.Minutes, ticket_ref = session.TicketRef }, cancellationToken);

        var opened = await connection.QuerySingleAsync<SessionRow>(new CommandDefinition(
            $"SELECT {SessionColumns} FROM platform_support_sessions s JOIN tenants t ON t.id = s.tenant_id WHERE s.id = @id",
            new { id }, transaction, cancellationToken: cancellationToken));

        await transaction.CommitAsync(cancellationToken);
        return new SupportSessionOpen(SupportSessionOpenStatus.Opened, opened.ToSession(), status);
    }

    public async Task<bool> EndAsync(PlatformActor actor, string sessionId, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var tenantId = await connection.QuerySingleOrDefaultAsync<string?>(new CommandDefinition("""
            SELECT tenant_id FROM platform_support_sessions
            WHERE id = @sessionId AND actor_user_id = @UserId AND ended_at IS NULL AND expires_at > UTC_TIMESTAMP()
            FOR UPDATE
            """, new { sessionId, actor.UserId }, transaction, cancellationToken: cancellationToken));
        if (tenantId is null)
        {
            return false;
        }

        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE platform_support_sessions SET ended_at = UTC_TIMESTAMP() WHERE id = @sessionId",
            new { sessionId }, transaction, cancellationToken: cancellationToken));
        await AuditAsync(connection, transaction, actor, "support_session.end", tenantId, sessionId, reason: null, summary: null, cancellationToken);

        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<IReadOnlyList<SupportSession>> ListOpenAsync(string userId, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<SessionRow>(new CommandDefinition($"""
            SELECT {SessionColumns} FROM platform_support_sessions s JOIN tenants t ON t.id = s.tenant_id
            WHERE s.actor_user_id = @userId AND s.ended_at IS NULL AND s.expires_at > UTC_TIMESTAMP()
            ORDER BY s.started_at DESC
            """, new { userId }, cancellationToken: cancellationToken));
        return rows.Select(row => row.ToSession()).ToList();
    }

    public async Task<OpenSupportSession?> FindOpenAsync(string sessionId, string userId, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<(string Id, string TenantId, string Mode)?>(new CommandDefinition("""
            SELECT s.id, s.tenant_id, s.mode FROM platform_support_sessions s
            JOIN tenants t ON t.id = s.tenant_id AND t.status IN ('trial', 'active')
            WHERE s.id = @sessionId AND s.actor_user_id = @userId AND s.ended_at IS NULL AND s.expires_at > UTC_TIMESTAMP()
            """, new { sessionId, userId }, cancellationToken: cancellationToken));
        return row is { } found ? new OpenSupportSession(found.Id, found.TenantId, found.Mode) : null;
    }

    public async Task<long> RecordRequestAsync(
        OpenSupportSession session, string userId, string requestId, string method, string path, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        await using var connection = await connections.OpenAsync(cancellationToken);
        return await connection.ExecuteScalarAsync<long>(new CommandDefinition("""
            INSERT INTO platform_audit_events (request_id, actor_user_id, action, target_tenant_id, target_id, support_session_id, method, path)
            VALUES (@requestId, @userId, 'support_session.request', @TenantId, @Id, @Id, @method, @path);
            SELECT LAST_INSERT_ID();
            """,
            new { requestId, userId, session.TenantId, session.Id, method, path = path.Length > 500 ? path[..500] : path },
            cancellationToken: cancellationToken));
    }

    public async Task SetRequestStatusAsync(long eventId, int statusCode, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE platform_audit_events SET status_code = @statusCode WHERE id = @eventId",
            new { eventId, statusCode }, cancellationToken: cancellationToken));
    }

    public async Task<(IReadOnlyList<CompanySupportSession> Sessions, int Total)> ListForCompanyAsync(
        string tenantId, Paging paging, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(paging);
        await using var connection = await connections.OpenAsync(cancellationToken);
        var total = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM platform_support_sessions WHERE tenant_id = @tenantId", new { tenantId }, cancellationToken: cancellationToken));
        var rows = await connection.QueryAsync<CompanySessionRow>(new CommandDefinition("""
            SELECT s.id, u.email AS actor_email, TRIM(CONCAT(COALESCE(u.first_name, ''), ' ', COALESCE(u.last_name, ''))) AS actor_name,
                   s.mode, s.reason, s.ticket_ref, s.started_at, s.expires_at, s.ended_at,
                   (SELECT COUNT(*) FROM platform_audit_events e
                    WHERE e.support_session_id = s.id AND e.action = 'support_session.request') AS request_count
            FROM platform_support_sessions s
            LEFT JOIN users u ON u.id = s.actor_user_id
            WHERE s.tenant_id = @tenantId
            ORDER BY s.started_at DESC, s.id
            LIMIT @Limit OFFSET @Offset
            """, new { tenantId, paging.Limit, paging.Offset }, cancellationToken: cancellationToken));
        var sessions = rows.Select(row => new CompanySupportSession(
                row.Id, row.ActorEmail, string.IsNullOrEmpty(row.ActorName) ? null : row.ActorName, row.Mode, row.Reason, row.TicketRef,
                Utc(row.StartedAt), Utc(row.ExpiresAt), row.EndedAt is { } ended ? Utc(ended) : null, (int)row.RequestCount))
            .ToList();
        return (sessions, total);
    }

    private static async Task AuditAsync(
        MySqlConnector.MySqlConnection connection, MySqlConnector.MySqlTransaction transaction, PlatformActor actor, string action, string tenantId,
        string sessionId, string? reason, object? summary, CancellationToken cancellationToken) =>
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO platform_audit_events (request_id, actor_user_id, action, target_tenant_id, target_id, support_session_id, reason, change_summary)
            VALUES (@RequestId, @UserId, @action, @tenantId, @sessionId, @sessionId, @reason, @summary)
            """,
            new { actor.RequestId, actor.UserId, action, tenantId, sessionId, reason, summary = summary is null ? null : JsonSerializer.Serialize(summary) },
            transaction, cancellationToken: cancellationToken));

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    private sealed class SessionRow
    {
        public string Id { get; init; } = string.Empty;
        public string TenantId { get; init; } = string.Empty;
        public string TenantName { get; init; } = string.Empty;
        public string TenantSlug { get; init; } = string.Empty;
        public string Mode { get; init; } = string.Empty;
        public string Reason { get; init; } = string.Empty;
        public string? TicketRef { get; init; }
        public DateTime StartedAt { get; init; }
        public DateTime ExpiresAt { get; init; }
        public DateTime? EndedAt { get; init; }

        public SupportSession ToSession() => new(
            Id, TenantId, TenantName, TenantSlug, Mode, Reason, TicketRef, Utc(StartedAt), Utc(ExpiresAt), EndedAt is { } ended ? Utc(ended) : null);
    }

    private sealed class CompanySessionRow
    {
        public string Id { get; init; } = string.Empty;
        public string? ActorEmail { get; init; }
        public string? ActorName { get; init; }
        public string Mode { get; init; } = string.Empty;
        public string Reason { get; init; } = string.Empty;
        public string? TicketRef { get; init; }
        public DateTime StartedAt { get; init; }
        public DateTime ExpiresAt { get; init; }
        public DateTime? EndedAt { get; init; }
        public long RequestCount { get; init; }
    }
}
