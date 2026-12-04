using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using NexoraRent.Core.Users;

namespace NexoraRent.Api.Auth;

internal sealed record IssuedRefreshToken(RefreshSession Session, string Token);

/// <summary>Whom a token was issued to: a <c>users</c> id for staff, a customer account of <see cref="TenantId"/> otherwise.</summary>
internal sealed record TokenSubject(string Id, SubjectType Type, string? TenantId)
{
    public static TokenSubject Of(User user) => new(user.Id, user.Subject, user.TenantId);

    /// <summary>Whether <paramref name="user"/> is this subject (id, type and tenant).</summary>
    public bool Is(User user) => Equals(Of(user));
}

/// <summary>A refresh token's subject and session, and whether the session began with a second factor.</summary>
internal sealed record RefreshClaims(TokenSubject Subject, string SessionId, bool Mfa);

/// <summary>
/// Access and refresh tokens (HS256), each with <c>userId</c>, <c>typ</c> (<c>staff</c> or
/// <c>customer</c>), for a customer <c>tid</c> (its tenant), <c>iat</c> and <c>exp</c>; refresh
/// tokens add <c>jti</c>, their session. A staff session started with a second factor carries
/// <c>amr: ["mfa"]</c> in both (docs/adr/0010-staff-mfa.md). An access token issued right after the
/// credentials were checked (sign-in, or re-authentication) carries <c>auth_time</c>, which sensitive
/// actions read (ADR 19); one issued by a refresh does not. A token without a valid <c>typ</c>, such as one issued
/// before the customer-accounts cutover, is refused (docs/adr/0004-staff-identity-and-customer-accounts.md).
/// No <c>nbf</c>, which would fail on a server whose clock is slightly behind.
/// </summary>
internal sealed class AuthTokens(JwtSecrets secrets, TimeProvider time)
{
    public const string UserIdClaim = "userId";
    public const string TypeClaim = "typ";
    public const string TenantClaim = "tid";
    public const string MethodsClaim = "amr";
    public const string MfaMethod = "mfa";
    public const string AuthTimeClaim = "auth_time";

    public static readonly TimeSpan AccessLifetime = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan RefreshLifetime = TimeSpan.FromDays(7);

    private static readonly JsonWebTokenHandler Handler = new() { SetDefaultTimesOnTokenCreation = false };

    private readonly SigningCredentials _access = new(new SymmetricSecurityKey(secrets.Access), SecurityAlgorithms.HmacSha256);
    private readonly SigningCredentials _refresh = new(new SymmetricSecurityKey(secrets.Refresh), SecurityAlgorithms.HmacSha256);

    /// <param name="credentialsChecked">The password (and second factor) were checked just now: adds <c>auth_time</c>.</param>
    public string CreateAccessToken(User subject, bool mfa = false, bool credentialsChecked = false)
    {
        ArgumentNullException.ThrowIfNull(subject);
        var now = time.GetUtcNow();
        var payload = Claims(TokenSubject.Of(subject), mfa);
        if (credentialsChecked)
        {
            payload[AuthTimeClaim] = now.ToUnixTimeSeconds();
        }

        payload["iat"] = now.ToUnixTimeSeconds();
        payload["exp"] = (now + AccessLifetime).ToUnixTimeSeconds();
        return Sign(payload, _access);
    }

    public IssuedRefreshToken CreateRefreshToken(User subject, bool mfa = false)
    {
        ArgumentNullException.ThrowIfNull(subject);
        var now = time.GetUtcNow();
        var sessionId = Guid.NewGuid().ToString();
        var claims = TokenSubject.Of(subject);
        var payload = Claims(claims, mfa);
        payload["iat"] = now.ToUnixTimeSeconds();
        payload["exp"] = (now + RefreshLifetime).ToUnixTimeSeconds();
        payload["jti"] = sessionId;
        var token = Sign(payload, _refresh);

        var session = new RefreshSession(sessionId, claims.Id, claims.Type, claims.TenantId, Hash(token), (now + RefreshLifetime).UtcDateTime);
        return new IssuedRefreshToken(session, token);
    }

    /// <summary>The subject and session of a valid, unexpired, typed refresh token; null for anything else.</summary>
    public async Task<RefreshClaims?> ReadRefreshTokenAsync(string token)
    {
        var result = await Handler.ValidateTokenAsync(token, new TokenValidationParameters
        {
            IssuerSigningKey = _refresh.Key,
            ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
            ValidateIssuer = false,
            ValidateAudience = false,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.Zero,
        });

        if (!result.IsValid || ReadSubject(name => result.Claims.TryGetValue(name, out var value) ? value as string : null) is not { } subject)
        {
            return null;
        }

        return result.Claims.TryGetValue("jti", out var jti) && jti is string { Length: > 0 } session
            ? new RefreshClaims(subject, session, result.Claims.TryGetValue(MethodsClaim, out var methods) && HasMfa(methods))
            : null;
    }

    /// <summary>Whether an <c>amr</c> claim value, one string or a list, names <c>mfa</c>.</summary>
    public static bool HasMfa(object? methods) => methods switch
    {
        string single => single == MfaMethod,
        IEnumerable<object> many => many.Any(method => method as string == MfaMethod),
        _ => false,
    };

    /// <summary>
    /// The subject of a token's claims: a <c>userId</c>, and <c>typ</c> <c>staff</c> without a tenant
    /// or <c>customer</c> with a <c>tid</c>. Null for anything else.
    /// </summary>
    public static TokenSubject? ReadSubject(Func<string, string?> claim)
    {
        ArgumentNullException.ThrowIfNull(claim);
        if (claim(UserIdClaim) is not { Length: > 0 } id)
        {
            return null;
        }

        var tenant = claim(TenantClaim);
        return claim(TypeClaim) switch
        {
            "staff" when tenant is null => new TokenSubject(id, SubjectType.Staff, null),
            "customer" when tenant is { Length: > 0 } => new TokenSubject(id, SubjectType.Customer, tenant),
            _ => null,
        };
    }

    /// <summary>The value stored in <c>refresh_token_sessions.token_hash</c>: lowercase hex SHA-256.</summary>
    public static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static Dictionary<string, object> Claims(TokenSubject subject, bool mfa)
    {
        var claims = new Dictionary<string, object>
        {
            [UserIdClaim] = subject.Id,
            [TypeClaim] = subject.Type == SubjectType.Customer ? "customer" : "staff",
        };
        if (subject.Type == SubjectType.Customer)
        {
            claims[TenantClaim] = subject.TenantId ?? throw new InvalidOperationException("A customer token needs the customer's tenant.");
        }

        if (mfa)
        {
            claims[MethodsClaim] = new[] { MfaMethod };
        }

        return claims;
    }

    private static string Sign(Dictionary<string, object> payload, SigningCredentials credentials) =>
        Handler.CreateToken(JsonSerializer.Serialize(payload), credentials);
}
