using System.Globalization;
using System.Security.Claims;
using System.Text;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace NexoraRent.IntegrationTests;

internal static class TestData
{
    public const string CustomerId = "11111111-1111-4111-8111-111111111111";
    public const string GolfId = "aaaaaaaa-0000-4000-8000-000000000001";
    public const string BmwId = "aaaaaaaa-0000-4000-8000-000000000002";
    public const string SkodaId = "aaaaaaaa-0000-4000-8000-000000000003";
    public const string FiatId = "aaaaaaaa-0000-4000-8000-000000000004";
    public const string OwnerId = "22222222-2222-4222-8222-222222222222";
    public const string OtherCustomerId = "33333333-3333-4333-8333-333333333333";
    public const string StaffId = "55555555-5555-4555-8555-555555555555";
    public const string DrenasId = "eeeeeeee-0000-4000-8000-000000000001";
    public const string AirportId = "eeeeeeee-0000-4000-8000-000000000002";
    public const string ClosedLocationId = "eeeeeeee-0000-4000-8000-000000000003";
    public const string GpsId = "ffffffff-0000-4000-8000-000000000001";
    public const string ChildSeatId = "ffffffff-0000-4000-8000-000000000002";
    public const string RetiredExtraId = "ffffffff-0000-4000-8000-000000000003";
    public const string CompletedUnreviewedId = "cccccccc-0000-4000-8000-000000000004";
    public const string OtherCustomersBookingId = "cccccccc-0000-4000-8000-000000000005";

    /// <summary>The tenant that owns the seed (and every customer account in it); set by <see cref="ApiFixture"/>.</summary>
    public static string TenantId { get; set; } = "";

    /// <summary>A staff access token (<c>typ</c> <c>staff</c>) for a <c>users</c> id.</summary>
    public static string AccessToken(string userId, TimeSpan? lifetime = null, string secret = ApiFixture.JwtSecret) =>
        Token([new Claim("userId", userId), new Claim("typ", "staff")], lifetime, secret);

    /// <summary>A staff access token issued right after a credential check (<c>auth_time</c>, ADR 19), <paramref name="signedInAgo"/> ago.</summary>
    public static string RecentToken(string userId, TimeSpan? signedInAgo = null) =>
        Token(
            [new Claim("userId", userId), new Claim("typ", "staff"),
             new Claim("auth_time", (DateTimeOffset.UtcNow - (signedInAgo ?? TimeSpan.Zero)).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture), ClaimValueTypes.Integer64)],
            null, ApiFixture.JwtSecret);

    /// <summary>A staff access token of a session that began with a second factor (<c>amr: ["mfa"]</c>, ADR 10).</summary>
    public static string MfaToken(string userId) =>
        Token([new Claim("userId", userId), new Claim("typ", "staff"), new Claim("amr", "mfa")], null, ApiFixture.JwtSecret);

    /// <summary>A customer access token for an account of <paramref name="tenantId"/> (the seed's tenant by default).</summary>
    public static string CustomerToken(string customerId, TimeSpan? lifetime = null, string secret = ApiFixture.JwtSecret, string? tenantId = null) =>
        Token([new Claim("userId", customerId), new Claim("typ", "customer"), new Claim("tid", tenantId ?? TenantId)], lifetime, secret);

    /// <summary>A token as issued before the customer-accounts cutover: <c>userId</c> only.</summary>
    public static string UntypedToken(string userId) => Token([new Claim("userId", userId)], null, ApiFixture.JwtSecret);

    /// <summary>The seeded customers get a customer token, everyone else a staff token.</summary>
    public static string TokenFor(string userId) =>
        userId is CustomerId or OtherCustomerId ? CustomerToken(userId) : AccessToken(userId);

    private static string Token(Claim[] claims, TimeSpan? lifetime, string secret)
    {
        var now = DateTime.UtcNow;
        var expires = now + (lifetime ?? TimeSpan.FromMinutes(15));
        var descriptor = new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(claims),
            IssuedAt = expires < now ? expires.AddMinutes(-15) : now,
            NotBefore = expires < now ? expires.AddMinutes(-15) : now,
            Expires = expires,
            SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret)), SecurityAlgorithms.HmacSha256),
        };

        return new JsonWebTokenHandler().CreateToken(descriptor);
    }
}
