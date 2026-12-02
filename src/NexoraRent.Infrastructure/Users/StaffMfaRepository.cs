using System.Data.Common;
using System.Text.Json;
using Dapper;
using NexoraRent.Core.Users;
using NexoraRent.Infrastructure.Data;

namespace NexoraRent.Infrastructure.Users;

/// <summary>
/// <c>staff_mfa</c>, <c>staff_mfa_recovery_codes</c> and <c>staff_mfa_challenges</c>
/// (docs/adr/0010-staff-mfa.md). Every "use once" rule is a conditional UPDATE, so two requests
/// with the same code or token cannot both succeed.
/// </summary>
public sealed class StaffMfaRepository(MySqlConnectionFactory connections) : IStaffMfaRepository
{
    public async Task<StaffMfa?> GetAsync(string userId, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<(string SecretSealed, DateTime? EnabledAt, long? LastUsedStep, long Left)?>(new CommandDefinition(
            """
            SELECT m.secret_sealed, m.enabled_at, m.last_used_step,
                   (SELECT COUNT(*) FROM staff_mfa_recovery_codes c WHERE c.user_id = m.user_id AND c.used_at IS NULL)
            FROM staff_mfa m
            WHERE m.user_id = @userId
            """,
            new { userId }, cancellationToken: cancellationToken));
        return row is { } found ? new StaffMfa(found.SecretSealed, found.EnabledAt, found.LastUsedStep, (int)found.Left) : null;
    }

    public async Task<bool> SavePendingAsync(string userId, string sealedSecret, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        // The row lock keeps a set-up from replacing a secret that is being enabled at the same time.
        var existing = await connection.QuerySingleOrDefaultAsync<(string UserId, DateTime? EnabledAt)?>(new CommandDefinition(
            "SELECT user_id, enabled_at FROM staff_mfa WHERE user_id = @userId FOR UPDATE",
            new { userId }, transaction, cancellationToken: cancellationToken));
        if (existing is { EnabledAt: not null })
        {
            return false;
        }

        await connection.ExecuteAsync(new CommandDefinition(
            existing is null
                ? "INSERT INTO staff_mfa (user_id, secret_sealed) VALUES (@userId, @sealedSecret)"
                : "UPDATE staff_mfa SET secret_sealed = @sealedSecret, last_used_step = NULL WHERE user_id = @userId",
            new { userId, sealedSecret }, transaction, cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<bool> EnableAsync(MfaActor actor, long timeStep, IReadOnlyList<string> recoveryCodeHashes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var enabled = await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE staff_mfa SET enabled_at = UTC_TIMESTAMP(), last_used_step = @timeStep WHERE user_id = @UserId AND enabled_at IS NULL",
            new { actor.UserId, timeStep }, transaction, cancellationToken: cancellationToken));
        if (enabled != 1)
        {
            return false;
        }

        await WriteCodesAsync(connection, transaction, actor.UserId, recoveryCodeHashes, cancellationToken);
        await AuditAsync(connection, transaction, actor, "staff_mfa.enabled", cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<bool> UseStepAsync(string userId, long timeStep, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        return await connection.ExecuteAsync(new CommandDefinition(
            """
            UPDATE staff_mfa SET last_used_step = @timeStep
            WHERE user_id = @userId AND enabled_at IS NOT NULL AND (last_used_step IS NULL OR last_used_step < @timeStep)
            """,
            new { userId, timeStep }, cancellationToken: cancellationToken)) == 1;
    }

    public async Task<bool> UseRecoveryCodeAsync(string userId, string codeHash, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        return await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE staff_mfa_recovery_codes SET used_at = UTC_TIMESTAMP() WHERE user_id = @userId AND code_hash = @codeHash AND used_at IS NULL",
            new { userId, codeHash }, cancellationToken: cancellationToken)) == 1;
    }

    public async Task ReplaceRecoveryCodesAsync(MfaActor actor, IReadOnlyList<string> recoveryCodeHashes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM staff_mfa_recovery_codes WHERE user_id = @UserId", new { actor.UserId }, transaction, cancellationToken: cancellationToken));
        await WriteCodesAsync(connection, transaction, actor.UserId, recoveryCodeHashes, cancellationToken);
        await AuditAsync(connection, transaction, actor, "staff_mfa.recovery_codes_replaced", cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task DisableAsync(MfaActor actor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            """
            DELETE FROM staff_mfa_recovery_codes WHERE user_id = @UserId;
            DELETE FROM staff_mfa_challenges WHERE user_id = @UserId;
            DELETE FROM staff_mfa WHERE user_id = @UserId;
            """,
            new { actor.UserId }, transaction, cancellationToken: cancellationToken));
        await AuditAsync(connection, transaction, actor, "staff_mfa.disabled", cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task CreateChallengeAsync(string userId, string tokenHash, DateTime expiresAt, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        // Expired challenges of this user go with each new one, so the table stays small.
        await connection.ExecuteAsync(new CommandDefinition(
            """
            DELETE FROM staff_mfa_challenges WHERE user_id = @userId AND expires_at < UTC_TIMESTAMP();
            INSERT INTO staff_mfa_challenges (id, user_id, token_hash, expires_at) VALUES (@id, @userId, @tokenHash, @expiresAt);
            """,
            new { id = Guid.NewGuid().ToString(), userId, tokenHash, expiresAt }, cancellationToken: cancellationToken));
    }

    public async Task<(string Id, string UserId)?> AttemptChallengeAsync(string tokenHash, int maxAttempts, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var counted = await connection.ExecuteAsync(new CommandDefinition(
            """
            UPDATE staff_mfa_challenges SET attempts = attempts + 1
            WHERE token_hash = @tokenHash AND used_at IS NULL AND expires_at > UTC_TIMESTAMP() AND attempts < @maxAttempts
            """,
            new { tokenHash, maxAttempts }, transaction, cancellationToken: cancellationToken));
        if (counted != 1)
        {
            return null;
        }

        var challenge = await connection.QuerySingleAsync<(string Id, string UserId)>(new CommandDefinition(
            "SELECT id, user_id FROM staff_mfa_challenges WHERE token_hash = @tokenHash",
            new { tokenHash }, transaction, cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
        return challenge;
    }

    public async Task<bool> CompleteChallengeAsync(string challengeId, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        return await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE staff_mfa_challenges SET used_at = UTC_TIMESTAMP() WHERE id = @challengeId AND used_at IS NULL",
            new { challengeId }, cancellationToken: cancellationToken)) == 1;
    }

    private static Task<int> WriteCodesAsync(DbConnection connection, DbTransaction transaction, string userId, IReadOnlyList<string> hashes, CancellationToken cancellationToken) =>
        connection.ExecuteAsync(new CommandDefinition(
            "INSERT INTO staff_mfa_recovery_codes (user_id, code_hash) VALUES (@userId, @hash)",
            hashes.Select(hash => new { userId, hash }), transaction, cancellationToken: cancellationToken));

    private static Task<int> AuditAsync(DbConnection connection, DbTransaction transaction, MfaActor actor, string action, CancellationToken cancellationToken) =>
        connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO platform_audit_events (request_id, actor_user_id, action, target_id, change_summary)
            VALUES (@RequestId, @UserId, @action, @UserId, @summary)
            """,
            new { actor.RequestId, actor.UserId, action, summary = JsonSerializer.Serialize(new { subject = "staff_user" }) },
            transaction, cancellationToken: cancellationToken));
}
