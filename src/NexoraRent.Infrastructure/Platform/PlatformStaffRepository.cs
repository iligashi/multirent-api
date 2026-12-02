using System.Text.Json;
using Dapper;
using MySqlConnector;
using NexoraRent.Core.Platform;
using NexoraRent.Infrastructure.Data;

namespace NexoraRent.Infrastructure.Platform;

public sealed class PlatformStaffRepository(MySqlConnectionFactory connections) : IPlatformStaffRepository
{
    public async Task<IReadOnlyList<string>> ListRolesAsync(string userId, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        var roles = await connection.QueryAsync<string>(new CommandDefinition(
            "SELECT role_key FROM platform_staff_assignments WHERE user_id = @userId ORDER BY role_key",
            new { userId }, cancellationToken: cancellationToken));
        return roles.ToList();
    }
}

/// <summary>
/// The first platform owner (ADR 9): granted only by the <c>grant-platform-owner</c> command, never
/// by an endpoint, and only while there is none. Running it again for that owner changes nothing;
/// for anyone else it is refused, so the command never becomes a way to add owners. The grant and
/// its <c>platform_audit_events</c> row are written in one transaction.
/// </summary>
public static class PlatformOwnerBootstrap
{
    public const string AuditAction = PlatformStaffAudit.Grant;

    public static async Task<PlatformOwnerGrant> GrantAsync(MySqlConnection connection, string email, CancellationToken cancellationToken)
    {
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var userId = await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT id FROM users WHERE email = @email FOR UPDATE", new { email = email.Trim() }, transaction, cancellationToken: cancellationToken));
        if (userId is null)
        {
            return PlatformOwnerGrant.UserNotFound;
        }

        // Customers' old users rows stay after ADR 4; only someone working for an open company is staff.
        var isStaff = await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (
              SELECT 1 FROM tenant_memberships m JOIN tenants t ON t.id = m.tenant_id
              WHERE m.user_id = @userId AND m.status = 'active' AND t.status IN ('active', 'trial'))
            """, new { userId }, transaction, cancellationToken: cancellationToken));
        if (!isStaff)
        {
            return PlatformOwnerGrant.NotStaff;
        }

        // Locks the owner rows (and, with none, the gap), so two runs cannot both grant a first owner.
        var owners = (await connection.QueryAsync<string>(new CommandDefinition(
            "SELECT user_id FROM platform_staff_assignments WHERE role_key = @role FOR UPDATE",
            new { role = PlatformRoles.Owner }, transaction, cancellationToken: cancellationToken))).ToList();
        if (owners.Contains(userId, StringComparer.Ordinal))
        {
            return PlatformOwnerGrant.AlreadyOwner;
        }

        if (owners.Count > 0)
        {
            return PlatformOwnerGrant.OwnerExists;
        }

        await connection.ExecuteAsync(new CommandDefinition(
            "INSERT INTO platform_staff_assignments (user_id, role_key) VALUES (@userId, @role)",
            new { userId, role = PlatformRoles.Owner }, transaction, cancellationToken: cancellationToken));

        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO platform_audit_events (actor_user_id, action, target_id, reason, change_summary)
            VALUES (NULL, @action, @userId, 'grant-platform-owner command', @summary)
            """,
            new { action = AuditAction, userId, summary = JsonSerializer.Serialize(new { role_key = PlatformRoles.Owner, via = "cli" }) },
            transaction, cancellationToken: cancellationToken));

        await transaction.CommitAsync(cancellationToken);
        return PlatformOwnerGrant.Granted;
    }
}
