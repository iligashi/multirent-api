using System.Globalization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using NexoraRent.Core.Users;

namespace NexoraRent.Api.Auth;

/// <summary>
/// Validates access tokens (HS256, signed with JWT_SECRET; claims in <see cref="AuthTokens"/>) and
/// loads their subject: a staff user from <c>users</c>, a customer from its tenant's
/// <c>customer_accounts</c>.
/// </summary>
internal static class JwtSetup
{
    private const string UserItemKey = "nexora.user";
    private const string MfaItemKey = "nexora.mfa";
    private const string AuthTimeItemKey = "nexora.auth_time";

    public static IServiceCollection AddJwtAuthentication(
        this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        var secrets = JwtSecrets.Load(configuration, environment);
        services.AddSingleton(secrets);
        services.AddSingleton<AuthTokens>();
        services.AddSingleton<RefreshCookie>();

        services
            .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                options.MapInboundClaims = false;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    IssuerSigningKey = new SymmetricSecurityKey(secrets.Access),
                    ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
                    ValidateIssuer = false,
                    ValidateAudience = false,
                    ValidateLifetime = true,
                    ClockSkew = TimeSpan.Zero,
                };
                options.Events = new JwtBearerEvents
                {
                    OnMessageReceived = ReadTokenLikeExpress,
                    OnTokenValidated = LoadUserAsync,
                    OnChallenge = WriteChallengeAsync,
                };
            });

        services.AddAuthorization();
        return services;
    }

    /// <summary>The signed-in user, loaded once per request after the token is validated.</summary>
    public static User? CurrentUser(this HttpContext context) => context.Items[UserItemKey] as User;

    /// <summary>Whether the access token is from a session started with a second factor (ADR 10).</summary>
    public static bool SignedInWithMfa(this HttpContext context) => context.Items[MfaItemKey] is true;

    /// <summary>Whether the access token's credentials were checked within <see cref="RecentSignIn.Window"/> (ADR 19).</summary>
    public static bool SignedInRecently(this HttpContext context) =>
        RecentSignIn.IsRecent(
            context.Items[AuthTimeItemKey] as DateTimeOffset?,
            context.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow());

    /// <summary>
    /// Express only accepts <c>Bearer &lt;token&gt;</c> with that exact casing and takes the
    /// second space-separated part as the token. Anything else counts as no token.
    /// </summary>
    private static Task ReadTokenLikeExpress(MessageReceivedContext context)
    {
        var header = context.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.Ordinal))
        {
            context.NoResult();
            return Task.CompletedTask;
        }

        context.Token = header.Split(' ')[1];
        return Task.CompletedTask;
    }

    private static async Task LoadUserAsync(TokenValidatedContext context)
    {
        var principal = context.Principal;
        var subject = principal is null ? null : AuthTokens.ReadSubject(name => principal.FindFirst(name)?.Value);
        if (subject is null)
        {
            // Untyped (issued before the customer-accounts cutover) or malformed: "Invalid token".
            context.Fail(new SecurityTokenValidationException("The token has no valid subject."));
            return;
        }

        var services = context.HttpContext.RequestServices;
        var cancellationToken = context.HttpContext.RequestAborted;
        var user = subject.Type == SubjectType.Customer
            ? await services.GetRequiredService<ICustomerAccountRepository>().GetByIdAsync(subject.TenantId!, subject.Id, cancellationToken)
            : await services.GetRequiredService<IUserRepository>().GetByIdAsync(subject.Id, cancellationToken);

        if (user is null)
        {
            context.Fail(new UserNotFoundException());
            return;
        }

        context.HttpContext.Items[UserItemKey] = user;
        context.HttpContext.Items[MfaItemKey] = principal!.FindAll(AuthTokens.MethodsClaim).Any(claim => claim.Value == AuthTokens.MfaMethod);
        if (long.TryParse(principal.FindFirst(AuthTokens.AuthTimeClaim)?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var authTime))
        {
            context.HttpContext.Items[AuthTimeItemKey] = DateTimeOffset.FromUnixTimeSeconds(authTime);
        }
    }

    /// <summary>Returns the same 401 messages as the Express <c>authenticate</c> middleware.</summary>
    private static async Task WriteChallengeAsync(JwtBearerChallengeContext context)
    {
        context.HandleResponse();

        var message = context.AuthenticateFailure switch
        {
            null => "Access token required",
            SecurityTokenExpiredException => "Token expired",
            UserNotFoundException => "User not found",
            _ => "Invalid token",
        };

        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        await context.Response.WriteAsJsonAsync(new { error = message });
    }

    private sealed class UserNotFoundException : Exception
    {
        public UserNotFoundException()
            : base("User not found")
        {
        }
    }
}
