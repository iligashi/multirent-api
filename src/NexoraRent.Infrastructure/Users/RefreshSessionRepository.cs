using Dapper;
using NexoraRent.Core.Users;
using NexoraRent.Infrastructure.Data;

namespace NexoraRent.Infrastructure.Users;

/// <summary>
/// Mirrors <c>server/src/services/refresh-tokens.js</c>. Times are compared with
/// <c>UTC_TIMESTAMP()</c> because <c>expires_at</c> is stored in UTC by both APIs,
/// whatever time zone the MySQL server runs in.
/// </summary>
public sealed class RefreshSessionRepository(MySqlConnectionFactory connections) : IRefreshSessionRepository
{
    private const string Insert = """
        INSERT INTO refresh_token_sessions (id, user_id, subject_type, tenant_id, token_hash, expires_at)
        VALUES (@Id, @UserId, @SubjectType, @TenantId, @TokenHash, @ExpiresAt)
        """;

    // A session matches its subject exactly: the id alone could be a staff user and, elsewhere, a customer.
    private const string SameSubject = "user_id = @UserId AND subject_type = @SubjectType AND tenant_id <=> @TenantId";

    public async Task CreateAsync(RefreshSession session, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(Insert, Row(session), cancellationToken: cancellationToken));
    }

    public async Task<bool> RotateAsync(string sessionId, string tokenHash, RefreshSession replacement, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(replacement);
        await using var connection = await connections.OpenAsync(cancellationToken);
        // Disposing without a commit rolls back, so an early return leaves the session untouched.
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        // The row lock taken here makes two refreshes with the same token race safely: one wins, one gets 0 rows.
        // Sessions from before the cutover have no subject_type and never match.
        var subject = Subject(replacement);
        var revoked = await connection.ExecuteAsync(new CommandDefinition(
            $"""
            UPDATE refresh_token_sessions
            SET revoked_at = UTC_TIMESTAMP()
            WHERE id = @sessionId AND token_hash = @tokenHash AND {SameSubject}
              AND revoked_at IS NULL AND expires_at > UTC_TIMESTAMP()
            """,
            new { sessionId, tokenHash, subject.UserId, subject.SubjectType, subject.TenantId },
            transaction, cancellationToken: cancellationToken));
        if (revoked != 1)
        {
            return false;
        }

        await connection.ExecuteAsync(new CommandDefinition(Insert, Row(replacement), transaction, cancellationToken: cancellationToken));
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE refresh_token_sessions SET replaced_by_session_id = @nextId WHERE id = @sessionId",
            new { nextId = replacement.Id, sessionId }, transaction, cancellationToken: cancellationToken));

        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task RevokeAsync(string tokenHash, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE refresh_token_sessions SET revoked_at = UTC_TIMESTAMP() WHERE token_hash = @tokenHash AND revoked_at IS NULL",
            new { tokenHash }, cancellationToken: cancellationToken));
    }

    public async Task RevokeAllAsync(User subject, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subject);
        await using var connection = await connections.OpenAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            $"UPDATE refresh_token_sessions SET revoked_at = UTC_TIMESTAMP() WHERE {SameSubject} AND revoked_at IS NULL",
            new SubjectRow(subject.Id, TypeName(subject.Subject), subject.TenantId), cancellationToken: cancellationToken));
    }

    private static string TypeName(SubjectType type) => type == SubjectType.Customer ? "customer" : "staff";

    private static SubjectRow Subject(RefreshSession session) => new(session.UserId, TypeName(session.SubjectType), session.TenantId);

    private static object Row(RefreshSession session) => new
    {
        session.Id,
        session.UserId,
        SubjectType = TypeName(session.SubjectType),
        session.TenantId,
        session.TokenHash,
        session.ExpiresAt,
    };

    private sealed record SubjectRow(string UserId, string SubjectType, string? TenantId);
}
