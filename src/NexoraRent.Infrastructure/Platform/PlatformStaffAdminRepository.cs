using System.Text.Json;
using Dapper;
using MySqlConnector;
using NexoraRent.Core.Platform;
using NexoraRent.Infrastructure.Data;

namespace NexoraRent.Infrastructure.Platform;

/// <summary>
/// Granting and revoking platform roles (ADR 9). Each change and its <c>platform_audit_events</c>
/// row are written in one transaction. Roles are read from the database on every request, so a
/// change takes effect at once; a revocation also ends the person's open support sessions that the
/// roles left no longer allow, instead of leaving them to fail request by request.
/// </summary>
public sealed class PlatformStaffAdminRepository(MySqlConnectionFactory connections) : IPlatformStaffAdminRepository
{
    private const string RevokedSessionReason = "Platform role revoked";

    public async Task<IReadOnlyList<PlatformStaffMember>> ListAsync(CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<GrantRow>(new CommandDefinition("""
            SELECT u.id AS UserId, u.email AS Email, u.first_name AS FirstName, u.last_name AS LastName,
                   (m.enabled_at IS NOT NULL) AS MfaEnabled,
                   a.role_key AS RoleKey, a.created_at AS GrantedAt, g.email AS GrantedByEmail
            FROM platform_staff_assignments a
            JOIN users u ON u.id = a.user_id
            LEFT JOIN users g ON g.id = a.granted_by
            LEFT JOIN staff_mfa m ON m.user_id = u.id
            ORDER BY u.email, a.role_key
            """, cancellationToken: cancellationToken));

        return rows
            .GroupBy(row => row.UserId, StringComparer.Ordinal)
            .Select(person =>
            {
                var first = person.First();
                return new PlatformStaffMember(
                    first.UserId,
                    first.Email,
                    first.FirstName,
                    first.LastName,
                    first.MfaEnabled,
                    person.Select(row => new PlatformRoleGrant(row.RoleKey, Utc(row.GrantedAt), row.GrantedByEmail)).ToList());
            })
            .ToList();
    }

    public async Task<PlatformGrant> GrantAsync(PlatformActor actor, PlatformRoleGrantInput input, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var userId = await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT id FROM users WHERE email = @Email FOR UPDATE", new { input.Email }, transaction, cancellationToken: cancellationToken));
        if (userId is null)
        {
            return new PlatformGrant(PlatformGrantStatus.NotStaff);
        }

        if (string.Equals(userId, actor.UserId, StringComparison.Ordinal))
        {
            return new PlatformGrant(PlatformGrantStatus.Self);
        }

        // Only someone who already works for an open company or the platform: a customer's old
        // users row (ADR 4) gets the same answer as an unknown email.
        var account = await connection.QuerySingleAsync<AccountRow>(new CommandDefinition("""
            SELECT
              EXISTS (
                SELECT 1 FROM tenant_memberships m JOIN tenants t ON t.id = m.tenant_id
                WHERE m.user_id = @userId AND m.status = 'active' AND t.status IN ('active', 'trial'))
              OR EXISTS (SELECT 1 FROM platform_staff_assignments WHERE user_id = @userId) AS IsStaff,
              EXISTS (SELECT 1 FROM staff_mfa WHERE user_id = @userId AND enabled_at IS NOT NULL) AS MfaEnabled,
              EXISTS (SELECT 1 FROM platform_staff_assignments WHERE user_id = @userId AND role_key = @RoleKey) AS HasRole
            """, new { userId, input.RoleKey }, transaction, cancellationToken: cancellationToken));
        if (!account.IsStaff)
        {
            return new PlatformGrant(PlatformGrantStatus.NotStaff);
        }

        // Every platform route needs a two-factor session (ADR 10), so a role without one is useless
        // at best; asking for it first means no platform account ever exists without a second factor.
        if (!account.MfaEnabled)
        {
            return new PlatformGrant(PlatformGrantStatus.MfaNotEnabled, userId);
        }

        if (account.HasRole)
        {
            return new PlatformGrant(PlatformGrantStatus.AlreadyGranted, userId);
        }

        await connection.ExecuteAsync(new CommandDefinition(
            "INSERT INTO platform_staff_assignments (user_id, role_key, granted_by) VALUES (@userId, @RoleKey, @granter)",
            new { userId, input.RoleKey, granter = actor.UserId }, transaction, cancellationToken: cancellationToken));
        await AuditAsync(connection, transaction, actor, PlatformStaffAudit.Grant, userId, input.Reason,
            new { role_key = input.RoleKey, email = input.Email }, cancellationToken);

        await transaction.CommitAsync(cancellationToken);
        return new PlatformGrant(PlatformGrantStatus.Granted, userId);
    }

    public async Task<PlatformRevoke> RevokeAsync(PlatformActor actor, string userId, PlatformRoleRevokeInput input, CancellationToken cancellationToken)
    {
        if (string.Equals(userId, actor.UserId, StringComparison.Ordinal))
        {
            return new PlatformRevoke(PlatformRevokeStatus.Self);
        }

        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        // Locks every holder of the role, so two owners revoking each other cannot leave none.
        var holders = (await connection.QueryAsync<string>(new CommandDefinition(
            "SELECT user_id FROM platform_staff_assignments WHERE role_key = @RoleKey FOR UPDATE",
            new { input.RoleKey }, transaction, cancellationToken: cancellationToken))).ToList();
        if (!holders.Contains(userId, StringComparer.Ordinal))
        {
            return new PlatformRevoke(PlatformRevokeStatus.NotGranted);
        }

        if (input.RoleKey == PlatformRoles.Owner && holders.Count == 1)
        {
            return new PlatformRevoke(PlatformRevokeStatus.LastOwner);
        }

        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM platform_staff_assignments WHERE user_id = @userId AND role_key = @RoleKey",
            new { userId, input.RoleKey }, transaction, cancellationToken: cancellationToken));

        var ended = await EndDisallowedSessionsAsync(connection, transaction, actor, userId, cancellationToken);

        var email = await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT email FROM users WHERE id = @userId", new { userId }, transaction, cancellationToken: cancellationToken));
        await AuditAsync(connection, transaction, actor, PlatformStaffAudit.Revoke, userId, input.Reason,
            new { role_key = input.RoleKey, email, ended_support_sessions = ended }, cancellationToken);

        await transaction.CommitAsync(cancellationToken);
        return new PlatformRevoke(PlatformRevokeStatus.Revoked, ended);
    }

    /// <summary>Ends the person's open support sessions whose mode their remaining roles no longer allow.</summary>
    private static async Task<int> EndDisallowedSessionsAsync(
        MySqlConnection connection, MySqlTransaction transaction, PlatformActor actor, string userId, CancellationToken cancellationToken)
    {
        var remaining = await connection.QueryAsync<string>(new CommandDefinition(
            "SELECT role_key FROM platform_staff_assignments WHERE user_id = @userId",
            new { userId }, transaction, cancellationToken: cancellationToken));
        var permissions = PlatformRoles.PermissionsFor(remaining);

        var open = await connection.QueryAsync<OpenSessionRow>(new CommandDefinition("""
            SELECT id AS Id, tenant_id AS TenantId, mode AS Mode FROM platform_support_sessions
            WHERE actor_user_id = @userId AND ended_at IS NULL AND expires_at > UTC_TIMESTAMP()
            FOR UPDATE
            """, new { userId }, transaction, cancellationToken: cancellationToken));

        var ended = 0;
        foreach (var session in open.Where(session => !permissions.Contains(SupportSessions.PermissionFor(session.Mode))))
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE platform_support_sessions SET ended_at = UTC_TIMESTAMP() WHERE id = @Id",
                new { session.Id }, transaction, cancellationToken: cancellationToken));
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO platform_audit_events (request_id, actor_user_id, action, target_tenant_id, target_id, support_session_id, reason, change_summary)
                VALUES (@RequestId, @UserId, 'support_session.end', @TenantId, @Id, @Id, @reason, @summary)
                """,
                new
                {
                    actor.RequestId,
                    actor.UserId,
                    session.TenantId,
                    session.Id,
                    reason = RevokedSessionReason,
                    summary = JsonSerializer.Serialize(new { session_user_id = userId }),
                },
                transaction, cancellationToken: cancellationToken));
            ended++;
        }

        return ended;
    }

    private static async Task AuditAsync(
        MySqlConnection connection, MySqlTransaction transaction, PlatformActor actor, string action, string targetUserId, string reason, object summary,
        CancellationToken cancellationToken) =>
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO platform_audit_events (request_id, actor_user_id, action, target_id, reason, change_summary)
            VALUES (@RequestId, @UserId, @action, @targetUserId, @reason, @summary)
            """,
            new { actor.RequestId, actor.UserId, action, targetUserId, reason, summary = JsonSerializer.Serialize(summary) },
            transaction, cancellationToken: cancellationToken));

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    private sealed class GrantRow
    {
        public string UserId { get; init; } = string.Empty;
        public string Email { get; init; } = string.Empty;
        public string? FirstName { get; init; }
        public string? LastName { get; init; }
        public bool MfaEnabled { get; init; }
        public string RoleKey { get; init; } = string.Empty;
        public DateTime GrantedAt { get; init; }
        public string? GrantedByEmail { get; init; }
    }

    private sealed class AccountRow
    {
        public bool IsStaff { get; init; }
        public bool MfaEnabled { get; init; }
        public bool HasRole { get; init; }
    }

    private sealed class OpenSessionRow
    {
        public string Id { get; init; } = string.Empty;
        public string TenantId { get; init; } = string.Empty;
        public string Mode { get; init; } = string.Empty;
    }
}
