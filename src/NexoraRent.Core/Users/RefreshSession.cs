namespace NexoraRent.Core.Users;

/// <summary>
/// A row of <c>refresh_token_sessions</c>. Only the SHA-256 hash of the refresh token is
/// stored, so a database leak does not hand out working tokens. <see cref="UserId"/> is the
/// subject's id: a <c>users</c> id for staff, a <c>customer_accounts</c> id (of
/// <see cref="TenantId"/>) for a customer.
/// </summary>
public sealed record RefreshSession(string Id, string UserId, SubjectType SubjectType, string? TenantId, string TokenHash, DateTime ExpiresAt);

/// <summary>Mirrors <c>server/src/services/refresh-tokens.js</c> in the Express API.</summary>
public interface IRefreshSessionRepository
{
    Task CreateAsync(RefreshSession session, CancellationToken cancellationToken);

    /// <summary>
    /// Revokes the session that matches <paramref name="sessionId"/>, <paramref name="tokenHash"/> and the
    /// replacement's subject (id, type and tenant), and stores <paramref name="replacement"/> in its place, in one
    /// transaction. False when the session is unknown, of another subject, expired or already revoked (each
    /// refresh token works once).
    /// </summary>
    Task<bool> RotateAsync(string sessionId, string tokenHash, RefreshSession replacement, CancellationToken cancellationToken);

    Task RevokeAsync(string tokenHash, CancellationToken cancellationToken);

    /// <summary>Ends every session of one subject.</summary>
    Task RevokeAllAsync(User subject, CancellationToken cancellationToken);
}
