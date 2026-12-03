using NexoraRent.Api.Auth;
using NexoraRent.Api.Http;
using NexoraRent.Core.Platform;

namespace NexoraRent.Api.Endpoints;

/// <summary>
/// The platform area (docs/adr/0009-platform-administration-and-support-access.md): runs in no
/// tenant, open only to users with a platform role, and each route checks a named platform
/// permission. Every write records its <c>platform_audit_events</c> row in the same transaction.
/// </summary>
internal static class PlatformEndpoints
{
    private const string CompanyNotFound = "Company not found";
    private const string PlatformStaffOwner = "Platform staff cannot be a company's owner; they reach a company through support sessions";
    private const string OwnRoles = "You cannot change your own platform roles";

    public static RouteGroupBuilder MapPlatformEndpoints(this RouteGroupBuilder api)
    {
        var platform = api.MapGroup("/platform").WithTags("Platform").RequirePlatform();

        // The caller's platform roles and permissions, for the admin app to show the platform area.
        platform.MapGet("/me", (HttpContext context) =>
            {
                var access = context.Platform();
                return Results.Ok(new { roles = access.Roles, permissions = access.Permissions.Order(StringComparer.Ordinal) });
            })
            .WithName("PlatformMe");

        var companies = platform.MapGroup("/companies");
        companies.MapGet("/", ListCompaniesAsync).RequirePlatformPermission(PlatformPermissions.TenantsRead).WithName("PlatformListCompanies");
        companies.MapPost("/", CreateCompanyAsync).RequirePlatformPermission(PlatformPermissions.TenantsCreate).WithName("PlatformCreateCompany");
        companies.MapPost("/{id}/owner-invitation", InviteOwnerAsync)
            .RequirePlatformPermission(PlatformPermissions.TenantsInviteOwner)
            .WithName("PlatformInviteCompanyOwner");
        MapTransition(companies, "/{id}/activate", TenantTransition.Activate, "PlatformActivateCompany");
        MapTransition(companies, "/{id}/suspend", TenantTransition.Suspend, "PlatformSuspendCompany");
        MapTransition(companies, "/{id}/reopen", TenantTransition.Reopen, "PlatformReopenCompany");
        MapTransition(companies, "/{id}/close", TenantTransition.Close, "PlatformCloseCompany");

        // Support sessions: the only way into a company's data. Opening one in write mode needs
        // platform.support.write on top of the route's platform.support.read.
        companies.MapPost("/{id}/support-sessions", OpenSupportSessionAsync)
            .RequirePlatformPermission(PlatformPermissions.SupportRead)
            .WithName("PlatformOpenSupportSession");
        var support = platform.MapGroup("/support-sessions");
        support.MapGet("/", ListOpenSupportSessionsAsync)
            .RequirePlatformPermission(PlatformPermissions.SupportRead)
            .WithName("PlatformListSupportSessions");
        support.MapPost("/{id}/end", EndSupportSessionAsync)
            .RequirePlatformPermission(PlatformPermissions.SupportRead)
            .WithName("PlatformEndSupportSession");

        // Platform staff (ADR 9): who holds which platform role. Only platform.staff.grant (the owner)
        // sees or changes it; the first owner still comes from the grant-platform-owner command.
        var staff = platform.MapGroup("/staff");
        staff.MapGet("/", ListStaffAsync).RequirePlatformPermission(PlatformPermissions.StaffGrant).WithName("PlatformListStaff");
        staff.MapPost("/", GrantRoleAsync).RequirePlatformPermission(PlatformPermissions.StaffGrant).WithName("PlatformGrantRole");
        staff.MapPost("/{userId}/revoke", RevokeRoleAsync).RequirePlatformPermission(PlatformPermissions.StaffGrant).WithName("PlatformRevokeRole");

        // The audit log (ADR 9): every platform action, and every request made in a support session.
        var audit = platform.MapGroup("/audit");
        audit.MapGet("/", ListAuditAsync).RequirePlatformPermission(PlatformPermissions.AuditRead).WithName("PlatformListAudit");
        audit.MapGet("/filters", async (IPlatformAuditRepository repository, CancellationToken cancellationToken) =>
                Results.Ok(await repository.FiltersAsync(cancellationToken)))
            .RequirePlatformPermission(PlatformPermissions.AuditRead)
            .WithName("PlatformAuditFilters");

        return api;
    }

    private static async Task<IResult> ListStaffAsync(IPlatformStaffAdminRepository repository, CancellationToken cancellationToken) =>
        Results.Ok(new
        {
            staff = await repository.ListAsync(cancellationToken),
            roles = PlatformRoles.Roles.Select(role => new
            {
                key = role,
                permissions = PlatformRoles.PermissionsFor([role]).Order(StringComparer.Ordinal),
            }),
        });

    private static async Task<IResult> GrantRoleAsync(HttpContext context, IPlatformStaffAdminRepository repository, CancellationToken cancellationToken)
    {
        var (body, bodyError) = await JsonBody.ReadObjectAsync(context.Request, cancellationToken);
        if (bodyError is not null)
        {
            return bodyError;
        }

        var (input, issues) = PlatformStaffRequest.ReadGrant(body);
        if (input is null)
        {
            return ErrorHandling.ValidationFailed(issues);
        }

        var result = await repository.GrantAsync(Actor(context), input, cancellationToken);
        return result.Status switch
        {
            PlatformGrantStatus.NotStaff => ErrorHandling.Error(StatusCodes.Status404NotFound, "No staff account has this email"),
            PlatformGrantStatus.Self => ErrorHandling.Error(StatusCodes.Status403Forbidden, OwnRoles),
            PlatformGrantStatus.MfaNotEnabled => ErrorHandling.Error(
                StatusCodes.Status409Conflict, "This person must set up two-factor sign-in before getting a platform role", "mfa_not_enabled"),
            PlatformGrantStatus.AlreadyGranted => ErrorHandling.Error(StatusCodes.Status409Conflict, "This person already has this role"),
            _ => Results.Json(new { grant = new { user_id = result.UserId, input.Email, role_key = input.RoleKey } }, statusCode: StatusCodes.Status201Created),
        };
    }

    private static async Task<IResult> RevokeRoleAsync(
        string userId, HttpContext context, IPlatformStaffAdminRepository repository, CancellationToken cancellationToken)
    {
        var (body, bodyError) = await JsonBody.ReadObjectAsync(context.Request, cancellationToken);
        if (bodyError is not null)
        {
            return bodyError;
        }

        var (input, issues) = PlatformStaffRequest.ReadRevoke(body);
        if (input is null)
        {
            return ErrorHandling.ValidationFailed(issues);
        }

        var result = await repository.RevokeAsync(Actor(context), userId, input, cancellationToken);
        return result.Status switch
        {
            PlatformRevokeStatus.NotGranted => ErrorHandling.Error(StatusCodes.Status404NotFound, "This person does not have this role"),
            PlatformRevokeStatus.Self => ErrorHandling.Error(StatusCodes.Status403Forbidden, OwnRoles),
            PlatformRevokeStatus.LastOwner => ErrorHandling.Error(StatusCodes.Status409Conflict, "The last platform owner cannot be removed"),
            _ => Results.Ok(new { revoked = true, ended_support_sessions = result.EndedSupportSessions }),
        };
    }

    private static async Task<IResult> ListAuditAsync(
        string? tenant_id, string? actor_user_id, string? action, string? support_session_id, string? from, string? to,
        string? requests, string? page, string? limit, IPlatformAuditRepository repository, CancellationToken cancellationToken)
    {
        var (query, issues) = AuditQuery.FromRaw(tenant_id, actor_user_id, action, support_session_id, from, to, requests, page, limit);
        if (query is null)
        {
            return ErrorHandling.ValidationFailed(issues);
        }

        var (events, total) = await repository.ListAsync(query, cancellationToken);
        return Results.Ok(new
        {
            events,
            pagination = new
            {
                page = query.Paging.Page,
                limit = query.Paging.Limit,
                total,
                pages = (int)Math.Ceiling(total / (double)query.Paging.Limit),
            },
        });
    }

    private static async Task<IResult> OpenSupportSessionAsync(
        string id, HttpContext context, ISupportSessionRepository repository, CancellationToken cancellationToken)
    {
        var (body, bodyError) = await JsonBody.ReadObjectAsync(context.Request, cancellationToken);
        if (bodyError is not null)
        {
            return bodyError;
        }

        var (session, issues) = SupportSessionRequest.ReadNew(body);
        if (session is null)
        {
            return ErrorHandling.ValidationFailed(issues);
        }

        if (!context.Platform().Has(SupportSessions.PermissionFor(session.Mode)))
        {
            return ErrorHandling.Error(StatusCodes.Status403Forbidden, "Platform access required");
        }

        var result = await repository.OpenAsync(Actor(context), id, session, cancellationToken);
        return result.Status switch
        {
            SupportSessionOpenStatus.NotFound => ErrorHandling.Error(StatusCodes.Status404NotFound, CompanyNotFound),
            SupportSessionOpenStatus.WrongStatus => ErrorHandling.Error(StatusCodes.Status409Conflict, $"The company is {result.CompanyStatus}"),
            SupportSessionOpenStatus.AlreadyOpen => ErrorHandling.Error(StatusCodes.Status409Conflict, "You already have an open support session for this company; end it first"),
            _ => Results.Json(new { support_session = result.Session }, statusCode: StatusCodes.Status201Created),
        };
    }

    private static async Task<IResult> ListOpenSupportSessionsAsync(HttpContext context, ISupportSessionRepository repository, CancellationToken cancellationToken) =>
        Results.Ok(new { support_sessions = await repository.ListOpenAsync(context.Platform().UserId, cancellationToken) });

    private static async Task<IResult> EndSupportSessionAsync(
        string id, HttpContext context, ISupportSessionRepository repository, CancellationToken cancellationToken) =>
        await repository.EndAsync(Actor(context), id, cancellationToken)
            ? Results.Ok(new { ended = true })
            : ErrorHandling.Error(StatusCodes.Status404NotFound, "No open support session of yours has this id");

    private static void MapTransition(RouteGroupBuilder companies, string pattern, TenantTransition transition, string name) =>
        companies.MapPost(pattern, (string id, HttpContext context, IPlatformCompanyRepository repository, CancellationToken cancellationToken) =>
                ChangeStatusAsync(id, transition, context, repository, cancellationToken))
            .RequirePlatformPermission(transition.Permission)
            .WithName(name);

    private static async Task<IResult> ListCompaniesAsync(IPlatformCompanyRepository repository, CancellationToken cancellationToken) =>
        Results.Ok(new { companies = await repository.ListAsync(cancellationToken) });

    private static async Task<IResult> CreateCompanyAsync(HttpContext context, IPlatformCompanyRepository repository, CancellationToken cancellationToken)
    {
        var (body, bodyError) = await JsonBody.ReadObjectAsync(context.Request, cancellationToken);
        if (bodyError is not null)
        {
            return bodyError;
        }

        var (company, issues) = CompanyRequest.ReadNew(body);
        if (company is null)
        {
            return ErrorHandling.ValidationFailed(issues);
        }

        var token = OwnerInvitationTokens.Create();
        var result = await repository.CreateAsync(Actor(context), company, OwnerInvitationTokens.Hash(token), cancellationToken);
        if (result.Status == CompanyCreateStatus.SlugTaken)
        {
            return ErrorHandling.Error(StatusCodes.Status409Conflict, "A company or store with this slug already exists");
        }

        if (result.Status == CompanyCreateStatus.OwnerIsPlatformStaff)
        {
            return ErrorHandling.Error(StatusCodes.Status409Conflict, PlatformStaffOwner);
        }

        return Results.Json(new
        {
            company = new { id = result.TenantId, company.Slug, company.Name, status = TenantStatuses.Trial, host = TenantSlugs.PlatformHost(company.Slug) },
            owner_invitation = Invitation(company.OwnerEmail, token),
        }, statusCode: StatusCodes.Status201Created);
    }

    private static async Task<IResult> InviteOwnerAsync(string id, HttpContext context, IPlatformCompanyRepository repository, CancellationToken cancellationToken)
    {
        var (body, bodyError) = await JsonBody.ReadObjectAsync(context.Request, cancellationToken);
        if (bodyError is not null)
        {
            return bodyError;
        }

        var (email, issues) = CompanyRequest.ReadInvitation(body);
        if (email is null)
        {
            return ErrorHandling.ValidationFailed(issues);
        }

        var token = OwnerInvitationTokens.Create();
        var result = await repository.InviteOwnerAsync(Actor(context), id, email, OwnerInvitationTokens.Hash(token), cancellationToken);
        return result.Status switch
        {
            CompanyChangeStatus.NotFound => ErrorHandling.Error(StatusCodes.Status404NotFound, CompanyNotFound),
            CompanyChangeStatus.WrongStatus => ErrorHandling.Error(StatusCodes.Status409Conflict, "A closed company takes no new owner"),
            CompanyChangeStatus.OwnerIsPlatformStaff => ErrorHandling.Error(StatusCodes.Status409Conflict, PlatformStaffOwner),
            _ => Results.Json(new { owner_invitation = Invitation(email, token) }, statusCode: StatusCodes.Status201Created),
        };
    }

    private static async Task<IResult> ChangeStatusAsync(
        string id, TenantTransition transition, HttpContext context, IPlatformCompanyRepository repository, CancellationToken cancellationToken)
    {
        var (body, bodyError) = await JsonBody.ReadObjectAsync(context.Request, cancellationToken);
        if (bodyError is not null)
        {
            return bodyError;
        }

        // Closing is final, so it needs the slug typed again.
        var closing = transition == TenantTransition.Close;
        var (reason, confirmSlug, issues) = CompanyRequest.ReadStatusChange(body, confirmSlug: closing);
        if (reason is null)
        {
            return ErrorHandling.ValidationFailed(issues);
        }

        var result = await repository.ChangeStatusAsync(Actor(context), id, transition, reason, confirmSlug, cancellationToken);
        return result.Status switch
        {
            CompanyChangeStatus.NotFound => ErrorHandling.Error(StatusCodes.Status404NotFound, CompanyNotFound),
            CompanyChangeStatus.SlugMismatch => ErrorHandling.Error(StatusCodes.Status400BadRequest, "confirm_slug does not match the company's slug"),
            CompanyChangeStatus.WrongStatus => ErrorHandling.Error(StatusCodes.Status409Conflict, $"The company is {result.CurrentStatus}"),
            _ => Results.Ok(new { company = new { id, status = result.CurrentStatus } }),
        };
    }

    private static PlatformActor Actor(HttpContext context) => new(context.Platform().UserId, context.TraceIdentifier);

    /// <summary>The token is in this response only; the database keeps its hash. Until the API sends email, the platform user passes it on.</summary>
    private static object Invitation(string email, string token) => new
    {
        email,
        token,
        expires_at = DateTime.UtcNow.Add(OwnerInvitationTokens.Lifetime),
    };
}
