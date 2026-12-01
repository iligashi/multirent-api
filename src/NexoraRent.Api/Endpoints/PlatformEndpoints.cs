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

        return api;
    }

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
