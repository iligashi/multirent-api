using System.Security.Cryptography;
using NexoraRent.Api.Auth;
using NexoraRent.Api.Http;
using NexoraRent.Core.Users;

namespace NexoraRent.Api.Endpoints;

/// <summary>
/// Two-factor sign-in for staff (docs/adr/0010-staff-mfa.md): the second sign-in step, and setting
/// it up. Under <c>/auth</c> so the refresh cookie (path <c>/api/v1/auth</c>) reaches them. Set-up
/// works with any staff session, so a platform user can enroll before the platform area lets them in.
/// </summary>
internal static class StaffMfaEndpoints
{
    private const string Issuer = "NexoraRent";

    public static RouteGroupBuilder MapStaffMfaEndpoints(this RouteGroupBuilder auth)
    {
        auth.MapPost("/staff/login/mfa", LoginAsync).RequireRateLimiting(RateLimiting.AuthPolicy).WithName("StaffLoginMfa");

        var mfa = auth.MapGroup("/staff/mfa").RequireAuthorization();
        mfa.MapGet("", StatusAsync).WithName("GetStaffMfa");
        mfa.MapPost("/setup", SetupAsync).RequireRateLimiting(RateLimiting.AuthPolicy).WithName("SetupStaffMfa");
        mfa.MapPost("/enable", EnableAsync).RequireRateLimiting(RateLimiting.AuthPolicy).WithName("EnableStaffMfa");
        mfa.MapPost("/recovery-codes", ReplaceRecoveryCodesAsync).RequireRateLimiting(RateLimiting.AuthPolicy).WithName("ReplaceStaffMfaRecoveryCodes");
        mfa.MapPost("/disable", DisableAsync).RequireRateLimiting(RateLimiting.AuthPolicy).WithName("DisableStaffMfa");

        // A recent sign-in for sensitive actions (ADR 19), without starting a new session.
        auth.MapPost("/staff/reauthenticate", ReauthenticateAsync)
            .RequireAuthorization()
            .RequireRateLimiting(RateLimiting.AuthPolicy)
            .WithName("ReauthenticateStaff");
        return auth;
    }

    internal static readonly IResult Unavailable =
        ErrorHandling.Error(StatusCodes.Status503ServiceUnavailable, "Two-factor sign-in is not available on this server");

    // 401 at sign-in. On the signed-in routes a wrong code or password is 400: a 401 there means the
    // session expired, and the admin app would renew it and send the code again.
    private static readonly IResult InvalidCode = ErrorHandling.Error(StatusCodes.Status401Unauthorized, "Invalid code");
    private static readonly IResult WrongCode = ErrorHandling.Error(StatusCodes.Status400BadRequest, "Invalid code", "invalid_code");

    private static async Task<IResult> LoginAsync(
        HttpContext context, IStaffMfaRepository repository, IUserRepository users, MfaProtection protection,
        SignIn signIn, TimeProvider time, CancellationToken cancellationToken)
    {
        var (body, bodyError) = await JsonBody.ReadObjectAsync(context.Request, cancellationToken);
        if (bodyError is not null)
        {
            return bodyError;
        }

        var (input, issues) = MfaRequest.ReadLogin(body);
        if (input is null)
        {
            return ErrorHandling.ValidationFailed(issues);
        }

        if (protection.Box is null)
        {
            return Unavailable;
        }

        var expired = ErrorHandling.Error(StatusCodes.Status401Unauthorized, "Sign-in expired, sign in again", "mfa_expired");
        if (await repository.AttemptChallengeAsync(AuthTokens.Hash(input.Token), StaffSignIn.MaxAttempts, cancellationToken) is not { } challenge)
        {
            return expired;
        }

        var user = await users.GetByIdAsync(challenge.UserId, cancellationToken);
        var settings = await repository.GetAsync(challenge.UserId, cancellationToken);
        if (user is null || settings is not { Enabled: true })
        {
            return expired;
        }

        if (!await ProveAsync(repository, protection.Box, user.Id, settings, input.Proof, time, cancellationToken))
        {
            return InvalidCode;
        }

        return await repository.CompleteChallengeAsync(challenge.Id, cancellationToken)
            ? await signIn.StartAsync(context, user, StatusCodes.Status200OK, cancellationToken, mfa: true)
            : expired;
    }

    private static async Task<IResult> StatusAsync(HttpContext context, IStaffMfaRepository repository, MfaProtection protection, CancellationToken cancellationToken)
    {
        if (StaffOnly(context) is { } refused)
        {
            return refused;
        }

        var settings = await repository.GetAsync(context.CurrentUser()!.Id, cancellationToken);
        return Results.Ok(new
        {
            enabled = settings?.Enabled == true,
            recovery_codes_left = settings?.Enabled == true ? settings.RecoveryCodesLeft : 0,
            available = protection.Box is not null,
            signed_in_with_mfa = context.SignedInWithMfa(),
        });
    }

    private static async Task<IResult> SetupAsync(HttpContext context, IStaffMfaRepository repository, MfaProtection protection, CancellationToken cancellationToken)
    {
        if (StaffOnly(context) is { } refused)
        {
            return refused;
        }

        if (protection.Box is null)
        {
            return Unavailable;
        }

        var user = context.CurrentUser()!;
        var secret = Totp.NewSecret();
        if (!await repository.SavePendingAsync(user.Id, protection.Box.Seal(user.Id, secret), cancellationToken))
        {
            return AlreadyOn();
        }

        // The secret is shown this once, for the QR code or to type in; it is never sent again.
        return Results.Ok(new { secret = Base32.Encode(secret), otpauth_uri = Totp.Uri(Issuer, user.Email, secret) });
    }

    private static async Task<IResult> EnableAsync(
        HttpContext context, IStaffMfaRepository repository, MfaProtection protection, RefreshCookie cookie,
        IRefreshSessionRepository sessions, SignIn signIn, TimeProvider time, CancellationToken cancellationToken)
    {
        if (StaffOnly(context) is { } refused)
        {
            return refused;
        }

        var (code, issues) = await ReadCodeAsync(context, cancellationToken);
        if (code is null)
        {
            return issues!;
        }

        if (protection.Box is null)
        {
            return Unavailable;
        }

        var user = context.CurrentUser()!;
        var settings = await repository.GetAsync(user.Id, cancellationToken);
        if (settings is null)
        {
            return ErrorHandling.Error(StatusCodes.Status409Conflict, "Start the set-up first");
        }

        if (settings.Enabled)
        {
            return AlreadyOn();
        }

        var secret = protection.Box.Open(user.Id, settings.SealedSecret);
        if (secret is null || Totp.Match(secret, code, time.GetUtcNow()) is not { } step)
        {
            return WrongCode;
        }

        var codes = RecoveryCodes.Generate();
        if (!await repository.EnableAsync(new MfaActor(user.Id, context.TraceIdentifier), step, codes.Select(RecoveryCodes.Hash).ToList(), cancellationToken))
        {
            return AlreadyOn();
        }

        // The code just given is a second factor: the session in this browser becomes a two-factor one.
        var current = cookie.Read(context.Request, SubjectType.Staff);
        if (!string.IsNullOrEmpty(current))
        {
            await sessions.RevokeAsync(AuthTokens.Hash(current), cancellationToken);
        }

        // Not a recent sign-in: only the new code was checked here, not the password (ADR 19).
        var accessToken = await signIn.IssueAsync(context, user, mfa: true, passwordChecked: false, cancellationToken);
        return Results.Ok(new EnabledResponse(codes, user, accessToken));
    }

    private static async Task<IResult> ReplaceRecoveryCodesAsync(
        HttpContext context, IStaffMfaRepository repository, MfaProtection protection, TimeProvider time, CancellationToken cancellationToken)
    {
        if (StaffOnly(context) is { } refused)
        {
            return refused;
        }

        var (code, issues) = await ReadCodeAsync(context, cancellationToken);
        if (code is null)
        {
            return issues!;
        }

        if (protection.Box is null)
        {
            return Unavailable;
        }

        var user = context.CurrentUser()!;
        var settings = await repository.GetAsync(user.Id, cancellationToken);
        if (settings is not { Enabled: true })
        {
            return NotOn();
        }

        if (!await ProveAsync(repository, protection.Box, user.Id, settings, new MfaProof(code, null), time, cancellationToken))
        {
            return WrongCode;
        }

        var codes = RecoveryCodes.Generate();
        await repository.ReplaceRecoveryCodesAsync(new MfaActor(user.Id, context.TraceIdentifier), codes.Select(RecoveryCodes.Hash).ToList(), cancellationToken);
        return Results.Ok(new { recovery_codes = codes });
    }

    private static async Task<IResult> DisableAsync(
        HttpContext context, IStaffMfaRepository repository, MfaProtection protection, IUserRepository users,
        IPasswordHasher passwords, TimeProvider time, CancellationToken cancellationToken)
    {
        if (StaffOnly(context) is { } refused)
        {
            return refused;
        }

        var (body, bodyError) = await JsonBody.ReadObjectAsync(context.Request, cancellationToken);
        if (bodyError is not null)
        {
            return bodyError;
        }

        var (input, issues) = MfaRequest.ReadDisable(body);
        if (input is null)
        {
            return ErrorHandling.ValidationFailed(issues);
        }

        if (protection.Box is null)
        {
            return Unavailable;
        }

        var user = context.CurrentUser()!;
        var settings = await repository.GetAsync(user.Id, cancellationToken);
        if (settings is not { Enabled: true })
        {
            return NotOn();
        }

        var credentials = await users.GetCredentialsByEmailAsync(user.Email, cancellationToken);
        if (credentials is null || credentials.User.Id != user.Id || !passwords.Verify(input.Password, credentials.PasswordHash))
        {
            return ErrorHandling.Error(StatusCodes.Status400BadRequest, "Wrong password", "wrong_password");
        }

        if (!await ProveAsync(repository, protection.Box, user.Id, settings, input.Proof, time, cancellationToken))
        {
            return WrongCode;
        }

        await repository.DisableAsync(new MfaActor(user.Id, context.TraceIdentifier), cancellationToken);
        return Results.NoContent();
    }

    /// <summary>
    /// Checks the password again, and the second factor when it is on, and answers with an access
    /// token of the same session that counts as a recent sign-in (ADR 19). The refresh token and its
    /// cookie are unchanged: a refreshed access token is not recent, so the check is needed again later.
    /// </summary>
    private static async Task<IResult> ReauthenticateAsync(
        HttpContext context, IStaffMfaRepository repository, MfaProtection protection, IUserRepository users,
        IPasswordHasher passwords, AuthTokens tokens, TimeProvider time, CancellationToken cancellationToken)
    {
        if (StaffOnly(context) is { } refused)
        {
            return refused;
        }

        var (body, bodyError) = await JsonBody.ReadObjectAsync(context.Request, cancellationToken);
        if (bodyError is not null)
        {
            return bodyError;
        }

        var (password, proof, issues) = MfaRequest.ReadReauthenticate(body);
        if (password is null)
        {
            return ErrorHandling.ValidationFailed(issues);
        }

        var user = context.CurrentUser()!;
        var credentials = await users.GetCredentialsByEmailAsync(user.Email, cancellationToken);
        if (credentials is null || credentials.User.Id != user.Id || !passwords.Verify(password, credentials.PasswordHash))
        {
            return ErrorHandling.Error(StatusCodes.Status400BadRequest, "Wrong password", "wrong_password");
        }

        var settings = await repository.GetAsync(user.Id, cancellationToken);
        if (settings is { Enabled: true })
        {
            if (protection.Box is null)
            {
                return Unavailable;
            }

            if (proof is null)
            {
                return ErrorHandling.Error(StatusCodes.Status400BadRequest, "Enter the code from your authenticator app", "code_required");
            }

            if (!await ProveAsync(repository, protection.Box, user.Id, settings, proof, time, cancellationToken))
            {
                return WrongCode;
            }
        }

        // The session's own second-factor claim is kept, never added: the refresh token decides it.
        return Results.Ok(new Reauthenticated(tokens.CreateAccessToken(user, context.SignedInWithMfa(), credentialsChecked: true)));
    }

    /// <summary>
    /// Checks a code (each time step once) or a recovery code (each once). The used step or code is
    /// stored before this returns true, so a replay of the same proof fails.
    /// </summary>
    private static async Task<bool> ProveAsync(
        IStaffMfaRepository repository, MfaSecretBox box, string userId, StaffMfa settings, MfaProof proof, TimeProvider time, CancellationToken cancellationToken)
    {
        if (proof.RecoveryCode is { } recovery)
        {
            return await repository.UseRecoveryCodeAsync(userId, RecoveryCodes.Hash(recovery), cancellationToken);
        }

        var secret = box.Open(userId, settings.SealedSecret);
        return secret is not null
            && Totp.Match(secret, proof.Code!, time.GetUtcNow()) is { } step
            && await repository.UseStepAsync(userId, step, cancellationToken);
    }

    private static async Task<(string? Code, IResult? Error)> ReadCodeAsync(HttpContext context, CancellationToken cancellationToken)
    {
        var (body, bodyError) = await JsonBody.ReadObjectAsync(context.Request, cancellationToken);
        if (bodyError is not null)
        {
            return (null, bodyError);
        }

        var (code, issues) = MfaRequest.ReadCode(body);
        return code is null ? (null, ErrorHandling.ValidationFailed(issues)) : (code, null);
    }

    private static IResult? StaffOnly(HttpContext context) =>
        context.CurrentUser()!.IsCustomer ? ErrorHandling.Error(StatusCodes.Status403Forbidden, "Admin access required") : null;

    private static IResult AlreadyOn() => ErrorHandling.Error(StatusCodes.Status409Conflict, "Two-factor sign-in is already on");

    private static IResult NotOn() => ErrorHandling.Error(StatusCodes.Status409Conflict, "Two-factor sign-in is not on");

    private sealed record Reauthenticated([property: System.Text.Json.Serialization.JsonPropertyName("accessToken")] string AccessToken);

    /// <summary>The recovery codes, shown once, and the new two-factor session's <c>{ user, accessToken }</c>.</summary>
    private sealed record EnabledResponse(
        IReadOnlyList<string> RecoveryCodes,
        User User,
        [property: System.Text.Json.Serialization.JsonPropertyName("accessToken")] string AccessToken);
}

/// <summary>
/// The end of a staff password check: a session, or for a user with two-factor sign-in on, a
/// challenge token for <c>/auth/staff/login/mfa</c> and no session yet.
/// </summary>
internal sealed class StaffSignIn(SignIn signIn, IStaffMfaRepository repository, MfaProtection protection, TimeProvider time)
{
    public const int MaxAttempts = 5;
    public static readonly TimeSpan ChallengeLifetime = TimeSpan.FromMinutes(5);

    public async Task<IResult> StartAsync(HttpContext context, User user, CancellationToken cancellationToken)
    {
        if ((await repository.GetAsync(user.Id, cancellationToken))?.Enabled != true)
        {
            return await signIn.StartAsync(context, user, StatusCodes.Status200OK, cancellationToken);
        }

        if (protection.Box is null)
        {
            return StaffMfaEndpoints.Unavailable;
        }

        var token = Base64Url(RandomNumberGenerator.GetBytes(32));
        await repository.CreateChallengeAsync(user.Id, AuthTokens.Hash(token), (time.GetUtcNow() + ChallengeLifetime).UtcDateTime, cancellationToken);
        return Results.Ok(new { mfa_required = true, mfa_token = token });
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
