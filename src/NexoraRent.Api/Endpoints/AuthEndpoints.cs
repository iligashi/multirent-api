using System.Text.Json.Serialization;
using NexoraRent.Api.Auth;
using NexoraRent.Api.Http;
using NexoraRent.Core.Platform;
using NexoraRent.Core.Tenancy;
using NexoraRent.Core.Users;

namespace NexoraRent.Api.Endpoints;

/// <summary>
/// Sign-in for both kinds of subject (docs/adr/0004-staff-identity-and-customer-accounts.md):
/// <list type="bullet">
/// <item>Customers sign up and in to the store's tenant (<c>/auth/register</c>, <c>/auth/login</c>,
/// <c>/auth/refresh</c>): their <c>customer_accounts</c>, behind the storefront host rules.</item>
/// <item>Staff sign in at <c>/auth/staff/login</c> and renew at <c>/auth/staff/refresh</c>: a
/// <c>users</c> identity with at least one active membership. Not tied to a store.</item>
/// </list>
/// Each kind has its own refresh cookie, so signing in to the admin and to a store in one browser
/// keeps both sessions. Statuses, messages and JSON are those of the Express routes.
/// </summary>
internal static class AuthEndpoints
{
    public static RouteGroupBuilder MapAuthEndpoints(this RouteGroupBuilder api)
    {
        var auth = api.MapGroup("/auth").WithTags("Auth");

        // Signing up, in and renewing a session happen in a store: the same host rules as the catalogue.
        auth.MapPost("/register", RegisterAsync).RequireRateLimiting(RateLimiting.AuthPolicy).RequireStorefront().WithName("Register");
        auth.MapPost("/login", LoginAsync).RequireRateLimiting(RateLimiting.AuthPolicy).RequireStorefront().WithName("Login");
        auth.MapPost("/refresh", RefreshCustomerAsync).AddEndpointFilter<TrustedOriginFilter>().RequireStorefront().WithName("RefreshSession");
        auth.MapPost("/logout", (HttpContext context, RefreshCookie cookie, IRefreshSessionRepository sessions, CancellationToken cancellationToken) =>
                LogoutAsync(context, cookie, sessions, SubjectType.Customer, cancellationToken))
            .AddEndpointFilter<TrustedOriginFilter>()
            .WithName("Logout");

        // Under /auth so the refresh cookie (path /api/v1/auth) reaches them.
        auth.MapPost("/staff/login", StaffLoginAsync).RequireRateLimiting(RateLimiting.AuthPolicy).WithName("StaffLogin");
        auth.MapStaffMfaEndpoints();
        auth.MapPost("/staff/refresh", RefreshStaffAsync).AddEndpointFilter<TrustedOriginFilter>().WithName("RefreshStaffSession");
        auth.MapPost("/staff/logout", (HttpContext context, RefreshCookie cookie, IRefreshSessionRepository sessions, CancellationToken cancellationToken) =>
                LogoutAsync(context, cookie, sessions, SubjectType.Staff, cancellationToken))
            .AddEndpointFilter<TrustedOriginFilter>()
            .WithName("StaffLogout");

        // An owner invitation from the platform (ADR 9): the token in the body is the proof, used once.
        auth.MapPost("/staff/invitations/accept", AcceptInvitationAsync).RequireRateLimiting(RateLimiting.AuthPolicy).WithName("AcceptStaffInvitation");

        // Where the signed-in staff user can work: their companies and platform permissions (ADR 6, 9).
        auth.MapGet("/staff/access", StaffAccessAsync).RequireAuthorization().WithName("GetStaffAccess");

        auth.MapPost("/logout-all", LogoutAllAsync).RequireAuthorization().WithName("LogoutEverywhere");

        // The signed-in subject's own record: a customer's account is found by the token's tenant.
        auth.MapGet("/me", (HttpContext context) => Results.Ok(new { user = context.CurrentUser() }))
            .RequireAuthorization()
            .WithName("GetCurrentUser");
        auth.MapGet("/me/loyalty", GetLoyaltyAsync).RequireAuthorization().RequireStorefront().WithName("GetLoyalty");
        auth.MapPut("/me", UpdateProfileAsync).RequireAuthorization().WithName("UpdateProfile");

        return api;
    }

    private static async Task<IResult> RegisterAsync(
        HttpContext context, RequestTenant tenant, ICustomerAccountRepository customers,
        IPasswordHasher passwords, SignIn signIn, CancellationToken cancellationToken)
    {
        var (body, bodyError) = await JsonBody.ReadObjectAsync(context.Request, cancellationToken);
        if (bodyError is not null)
        {
            return bodyError;
        }

        var (input, issues) = AuthRequest.ReadRegister(body);
        if (input is null)
        {
            return ErrorHandling.ValidationFailed(issues);
        }

        var customer = await customers.CreateAsync(
            tenant.Id,
            new NewUser(input.Email, passwords.Hash(input.Password), input.FirstName, input.LastName, input.Phone),
            cancellationToken);
        return customer is null
            ? EmailTaken()
            : await signIn.StartAsync(context, customer, StatusCodes.Status201Created, cancellationToken);
    }

    private static async Task<IResult> LoginAsync(
        HttpContext context, RequestTenant tenant, ICustomerAccountRepository customers,
        IPasswordHasher passwords, SignIn signIn, CancellationToken cancellationToken)
    {
        var (body, bodyError) = await JsonBody.ReadObjectAsync(context.Request, cancellationToken);
        if (bodyError is not null)
        {
            return bodyError;
        }

        var (input, issues) = AuthRequest.ReadLogin(body);
        if (input is null)
        {
            return ErrorHandling.ValidationFailed(issues);
        }

        var credentials = await customers.GetCredentialsByEmailAsync(tenant.Id, input.Email, cancellationToken);
        return await VerifyAsync(context, input, credentials, passwords, signIn, cancellationToken);
    }

    private static async Task<IResult> StaffLoginAsync(
        HttpContext context, IUserRepository users, IMembershipRepository memberships, IPlatformStaffRepository platform,
        IPasswordHasher passwords, StaffSignIn signIn, CancellationToken cancellationToken)
    {
        var (body, bodyError) = await JsonBody.ReadObjectAsync(context.Request, cancellationToken);
        if (bodyError is not null)
        {
            return bodyError;
        }

        var (input, issues) = AuthRequest.ReadLogin(body);
        if (input is null)
        {
            return ErrorHandling.ValidationFailed(issues);
        }

        var credentials = await users.GetCredentialsByEmailAsync(input.Email, cancellationToken);

        // Only staff of at least one company, or platform staff (ADR 9): a customer's legacy users
        // row, or a former employee, gets the same answer as an unknown email.
        if (credentials is not null
            && (await memberships.ListActiveAsync(credentials.User.Id, cancellationToken)).Count == 0
            && (await platform.ListRolesAsync(credentials.User.Id, cancellationToken)).Count == 0)
        {
            credentials = null;
        }

        if (credentials is null)
        {
            passwords.VerifyNothing(input.Password);
            return InvalidCredentials();
        }

        // With two-factor sign-in on, the right password only opens the second step (ADR 10).
        return passwords.Verify(input.Password, credentials.PasswordHash)
            ? await signIn.StartAsync(context, credentials.User, cancellationToken)
            : InvalidCredentials();
    }

    private static async Task<IResult> StaffAccessAsync(
        HttpContext context, IMembershipRepository memberships, IPlatformStaffRepository platform, CancellationToken cancellationToken)
    {
        var user = context.CurrentUser()!;
        if (user.IsCustomer)
        {
            return ErrorHandling.Error(StatusCodes.Status403Forbidden, "Admin access required");
        }

        var companies = await memberships.ListCompaniesAsync(user.Id, cancellationToken);
        var roles = await platform.ListRolesAsync(user.Id, cancellationToken);
        return Results.Ok(new
        {
            // role: the display role of TenantRoles.DisplayRole for this company; access is still checked per request.
            companies = companies.Select(company => new
            {
                company.Id,
                company.Slug,
                company.Name,
                company.Status,
                role = TenantRoles.DisplayRole(hasActiveMembership: true, company.Roles),
                // ADR 18: null for the whole company, else the only branches they work in.
                branch_ids = company.BranchIds,
                // What the admin app may offer (ADR 23: a branch manager's team page); the API still checks each request.
                permissions = RolePermissions.For(company.Roles).Order(StringComparer.Ordinal),
            }),
            platform = new { roles, permissions = PlatformRoles.PermissionsFor(roles).Order(StringComparer.Ordinal) },
        });
    }

    private static async Task<IResult> AcceptInvitationAsync(
        HttpContext context, IPlatformCompanyRepository companies, IPasswordHasher passwords, CancellationToken cancellationToken)
    {
        var (body, bodyError) = await JsonBody.ReadObjectAsync(context.Request, cancellationToken);
        if (bodyError is not null)
        {
            return bodyError;
        }

        var (input, issues) = CompanyRequest.ReadAccept(body);
        if (input is null)
        {
            return ErrorHandling.ValidationFailed(issues);
        }

        var result = await companies.AcceptInvitationAsync(OwnerInvitationTokens.Hash(input.Token), input, passwords, context.TraceIdentifier, cancellationToken);
        return result.Status switch
        {
            InvitationAcceptStatus.Invalid => ErrorHandling.Error(StatusCodes.Status400BadRequest, "This invitation is invalid, used or expired"),
            InvitationAcceptStatus.PlatformStaff => ErrorHandling.Error(StatusCodes.Status409Conflict, "Platform staff cannot join a company; they reach it through support sessions"),
            InvitationAcceptStatus.AlreadyMember => ErrorHandling.Error(StatusCodes.Status409Conflict,
                "You are already on this company's staff; ask for your branches to be changed instead"),
            InvitationAcceptStatus.WrongPassword => ErrorHandling.Error(StatusCodes.Status401Unauthorized, "Wrong password for the existing account of this email"),
            InvitationAcceptStatus.DetailsRequired => ErrorHandling.Error(StatusCodes.Status400BadRequest,
                $"first_name, last_name and a password of at least {CompanyRequest.MinNewPasswordLength} characters are required for a new account"),
            _ => Results.Ok(new { message = "Invitation accepted", tenant = new { id = result.TenantId, slug = result.TenantSlug, name = result.TenantName } }),
        };
    }

    private static async Task<IResult> VerifyAsync(
        HttpContext context, LoginInput input, UserCredentials? credentials, IPasswordHasher passwords, SignIn signIn, CancellationToken cancellationToken)
    {
        if (credentials is null)
        {
            // As long as a real check, so the response time does not reveal who has an account.
            passwords.VerifyNothing(input.Password);
            return InvalidCredentials();
        }

        return passwords.Verify(input.Password, credentials.PasswordHash)
            ? await signIn.StartAsync(context, credentials.User, StatusCodes.Status200OK, cancellationToken)
            : InvalidCredentials();
    }

    private static Task<IResult> RefreshCustomerAsync(
        HttpContext context, RequestTenant tenant, AuthTokens tokens, RefreshCookie cookie,
        IRefreshSessionRepository sessions, ICustomerAccountRepository customers, CancellationToken cancellationToken) =>
        RefreshAsync(
            context, tokens, cookie, sessions, SubjectType.Customer,
            // Only a session of this store's tenant renews here.
            subject => subject.TenantId == tenant.Id
                ? customers.GetByIdAsync(subject.TenantId, subject.Id, cancellationToken)
                : Task.FromResult<User?>(null),
            cancellationToken);

    private static Task<IResult> RefreshStaffAsync(
        HttpContext context, AuthTokens tokens, RefreshCookie cookie,
        IRefreshSessionRepository sessions, IUserRepository users, CancellationToken cancellationToken) =>
        RefreshAsync(context, tokens, cookie, sessions, SubjectType.Staff, subject => users.GetByIdAsync(subject.Id, cancellationToken), cancellationToken);

    private static async Task<IResult> RefreshAsync(
        HttpContext context, AuthTokens tokens, RefreshCookie cookie, IRefreshSessionRepository sessions,
        SubjectType type, Func<TokenSubject, Task<User?>> load, CancellationToken cancellationToken)
    {
        var token = cookie.Read(context.Request, type);
        if (string.IsNullOrEmpty(token))
        {
            return ErrorHandling.Error(StatusCodes.Status401Unauthorized, "Refresh token required");
        }

        var claims = await tokens.ReadRefreshTokenAsync(token);
        if (claims is null || claims.Subject.Type != type)
        {
            cookie.Clear(context.Response, type);
            return ErrorHandling.Error(StatusCodes.Status401Unauthorized, "Invalid refresh token");
        }

        var user = await load(claims.Subject);
        if (user is null || !claims.Subject.Is(user))
        {
            cookie.Clear(context.Response, type);
            return ErrorHandling.Error(StatusCodes.Status401Unauthorized, "Refresh token has expired or been revoked");
        }

        // A two-factor session stays one; the claim is signed, so it cannot be added here.
        var next = tokens.CreateRefreshToken(user, claims.Mfa);
        if (!await sessions.RotateAsync(claims.SessionId, AuthTokens.Hash(token), next.Session, cancellationToken))
        {
            cookie.Clear(context.Response, type);
            return ErrorHandling.Error(StatusCodes.Status401Unauthorized, "Refresh token has expired or been revoked");
        }

        cookie.Write(context.Response, next.Token, type);
        return Results.Ok(new SignedIn(user, tokens.CreateAccessToken(user, claims.Mfa)));
    }

    private static async Task<IResult> LogoutAsync(
        HttpContext context, RefreshCookie cookie, IRefreshSessionRepository sessions, SubjectType type, CancellationToken cancellationToken)
    {
        var token = cookie.Read(context.Request, type);
        if (!string.IsNullOrEmpty(token))
        {
            await sessions.RevokeAsync(AuthTokens.Hash(token), cancellationToken);
        }

        cookie.Clear(context.Response, type);
        return Results.NoContent();
    }

    private static async Task<IResult> LogoutAllAsync(
        HttpContext context, RefreshCookie cookie, IRefreshSessionRepository sessions, CancellationToken cancellationToken)
    {
        var user = context.CurrentUser()!;
        await sessions.RevokeAllAsync(user, cancellationToken);
        cookie.Clear(context.Response, user.Subject);
        return Results.NoContent();
    }

    private static async Task<IResult> GetLoyaltyAsync(
        HttpContext context, RequestTenant tenant, ICustomerAccountRepository customers, CancellationToken cancellationToken)
    {
        // Staff identities do not collect points; the storefront filter has matched a customer's tenant.
        var user = context.CurrentUser()!;
        var loyalty = user.IsCustomer ? await customers.GetLoyaltyAsync(tenant.Id, user.Id, cancellationToken) : null;
        return Results.Ok(loyalty ?? LoyaltySummary.Empty);
    }

    private static async Task<IResult> UpdateProfileAsync(
        HttpContext context, IUserRepository users, ICustomerAccountRepository customers, CancellationToken cancellationToken)
    {
        var (body, bodyError) = await JsonBody.ReadObjectAsync(context.Request, cancellationToken);
        if (bodyError is not null)
        {
            return bodyError;
        }

        var (changes, issues) = AuthRequest.ReadProfile(body);
        if (changes is null)
        {
            return ErrorHandling.ValidationFailed(issues);
        }

        var current = context.CurrentUser()!;
        var user = current.IsCustomer
            ? await customers.UpdateProfileAsync(current.TenantId!, current.Id, changes, cancellationToken)
            : await users.UpdateProfileAsync(current.Id, changes, cancellationToken);
        return Results.Ok(new { user });
    }

    private static IResult EmailTaken() => ErrorHandling.Error(StatusCodes.Status409Conflict, "Email already registered");

    // Same message for an unknown email and a wrong password, so sign-in does not reveal who has an account.
    private static IResult InvalidCredentials() => ErrorHandling.Error(StatusCodes.Status401Unauthorized, "Invalid email or password");
}

/// <summary><c>{ user, accessToken }</c>. The key stays camelCase, as in Express, despite the snake_case policy.</summary>
internal sealed record SignedIn(User User, [property: JsonPropertyName("accessToken")] string AccessToken);

/// <summary>Starts a session after sign-up or sign-in: a stored refresh session, its cookie, and an access token.</summary>
internal sealed class SignIn(AuthTokens tokens, RefreshCookie cookie, IRefreshSessionRepository sessions)
{
    public async Task<IResult> StartAsync(HttpContext context, User user, int statusCode, CancellationToken cancellationToken, bool mfa = false) =>
        Results.Json(new SignedIn(user, await IssueAsync(context, user, mfa, passwordChecked: true, cancellationToken)), statusCode: statusCode);

    /// <summary>Stores the refresh session, writes its cookie and returns the access token.</summary>
    /// <param name="passwordChecked">
    /// The password was checked for this session just now (sign-in, sign-up, the second sign-in step
    /// that follows it). Only then is a staff token a recent sign-in (ADR 19); turning two-factor
    /// sign-in on proves only the new code, which a stolen session could set up.
    /// </param>
    public async Task<string> IssueAsync(HttpContext context, User user, bool mfa, bool passwordChecked, CancellationToken cancellationToken)
    {
        var refresh = tokens.CreateRefreshToken(user, mfa);
        await sessions.CreateAsync(refresh.Session, cancellationToken);
        cookie.Write(context.Response, refresh.Token, user.Subject);
        // Customers have no sensitive actions; their tokens stay as they were.
        return tokens.CreateAccessToken(user, mfa, credentialsChecked: passwordChecked && user.Subject == SubjectType.Staff);
    }
}
