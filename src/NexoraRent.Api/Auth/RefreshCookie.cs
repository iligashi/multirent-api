using NexoraRent.Api.Http;
using NexoraRent.Core.Users;

namespace NexoraRent.Api.Auth;

/// <summary>
/// The refresh cookies, with the options of <c>refreshCookieOptions</c> in Express: HttpOnly,
/// Secure in production, SameSite from COOKIE_SAME_SITE, and only sent to <c>/api/v1/auth</c>, so
/// no other route ever sees them. Customers use <c>refreshToken</c>, staff <c>staffRefreshToken</c>,
/// so a store and the admin open in one browser keep separate sessions.
/// </summary>
internal sealed class RefreshCookie(IConfiguration configuration, IHostEnvironment environment, TimeProvider time)
{
    public const string CustomerName = "refreshToken";
    public const string StaffName = "staffRefreshToken";
    private const string Path = "/api/v1/auth";

    private readonly SameSiteMode _sameSite = LegacyEnvironment.CookieSameSite(configuration);
    private readonly bool _secure = environment.IsProduction();

    public static string Name(SubjectType type) => type == SubjectType.Customer ? CustomerName : StaffName;

#pragma warning disable CA1822 // Instance methods, like Write and Clear: callers take the cookie as a service.
    public string? Read(HttpRequest request, SubjectType type) => request.Cookies[Name(type)];
#pragma warning restore CA1822

    public void Write(HttpResponse response, string token, SubjectType type) =>
        response.Cookies.Append(Name(type), token, new CookieOptions
        {
            HttpOnly = true,
            Secure = _secure,
            SameSite = _sameSite,
            Path = Path,
            MaxAge = AuthTokens.RefreshLifetime,
            Expires = time.GetUtcNow() + AuthTokens.RefreshLifetime,
        });

    /// <summary>Expires the cookie. The path, SameSite and Secure flags must match or browsers keep it.</summary>
    public void Clear(HttpResponse response, SubjectType type) =>
        response.Cookies.Delete(Name(type), new CookieOptions
        {
            HttpOnly = true,
            Secure = _secure,
            SameSite = _sameSite,
            Path = Path,
        });
}
