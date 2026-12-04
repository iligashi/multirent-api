using NexoraRent.Api.Auth;
using NexoraRent.Api.Http;
using NexoraRent.Core.Platform;
using NexoraRent.Core.Tenancy;

namespace NexoraRent.Api.Endpoints;

/// <summary>
/// A company's own staff (ADR 17): who works there, inviting colleagues, their roles and their
/// access. <c>staff.manage</c> for all of it; owners are managed only with <c>staff.owners.manage</c>.
/// </summary>
internal static class AdminStaffEndpoints
{
    private const string MemberNotFound = "Staff member not found";
    private const string InvitationNotFound = "Invitation not found";
    private const string OwnersOnly = "Only an owner can invite or change an owner";
    private const string Self = "You cannot change your own roles or access";
    private const string AlreadyMember = "This person is already on the staff; change their roles instead";
    private const string PlatformStaff = "Platform staff cannot join a company; they reach it through support sessions";
    private const string RoleNotAllowed = "role_keys must be standard roles that can be given";
    private const string OwnerUnscoped = "An owner always works across the whole company";
    private const string BranchNotFound = "branch_ids must be branches of this company";
    private const string RecentSignInRequired = "Confirm your password to change an owner";

    public static RouteGroupBuilder MapAdminStaffEndpoints(this RouteGroupBuilder api)
    {
        var staff = api.MapGroup("/admin/staff").WithTags("Admin: staff").RequireStaff(Permissions.StaffManage);

        staff.MapGet("/", ListAsync).WithName("AdminListStaff");
        staff.MapPost("/invitations", InviteAsync).WithName("AdminInviteStaff");
        staff.MapDelete("/invitations/{invitationId}", RevokeAsync).WithName("AdminRevokeStaffInvitation");
        staff.MapPut("/{membershipId}/roles", SetRolesAsync).WithName("AdminSetStaffRoles");
        staff.MapPut("/{membershipId}/status", SetStatusAsync).WithName("AdminSetStaffStatus");
        staff.MapPut("/{membershipId}/branches", SetBranchesAsync).WithName("AdminSetStaffBranches");

        return api;
    }

    private static async Task<IResult> ListAsync(HttpContext context, RequestTenant tenant, ICompanyStaffRepository repository, CancellationToken cancellationToken)
    {
        var list = await repository.ListAsync(tenant.Id, cancellationToken);
        var me = context.Staff().MembershipId;
        return Results.Ok(new
        {
            members = list.Members.Select(member => Member(member, me)),
            invitations = list.Invitations,
            assignable_roles = CompanyStaffRules.Assignable,
            manages_owners = context.Staff().Has(Permissions.StaffOwnersManage),
        });
    }

    private static async Task<IResult> InviteAsync(HttpContext context, RequestTenant tenant, ICompanyStaffRepository repository, CancellationToken cancellationToken)
    {
        var (body, bodyError) = await JsonBody.ReadObjectAsync(context.Request, cancellationToken);
        if (bodyError is not null)
        {
            return bodyError;
        }

        var (email, roleKey, issues) = CompanyStaffRequest.ReadInvite(body);
        if (email is null || roleKey is null)
        {
            return ErrorHandling.ValidationFailed(issues);
        }

        var token = OwnerInvitationTokens.Create();
        var result = await repository.InviteAsync(
            tenant.Id, Actor(context), context.CurrentUser()!.Id, email, roleKey, OwnerInvitationTokens.Hash(token), cancellationToken);
        return result.Status switch
        {
            // The token is in this response only; the database keeps its hash (as for owner invitations, ADR 9).
            StaffChangeStatus.Changed => Results.Json(new { invitation = result.Invitation, token }, statusCode: StatusCodes.Status201Created),
            var status => Refused(status),
        };
    }

    private static async Task<IResult> RevokeAsync(
        string invitationId, HttpContext context, RequestTenant tenant, ICompanyStaffRepository repository, CancellationToken cancellationToken)
    {
        var status = await repository.RevokeInvitationAsync(tenant.Id, Actor(context), invitationId, cancellationToken);
        return status == StaffChangeStatus.Changed ? Results.NoContent() : Refused(status, InvitationNotFound);
    }

    private static async Task<IResult> SetRolesAsync(
        string membershipId, HttpContext context, RequestTenant tenant, ICompanyStaffRepository repository, CancellationToken cancellationToken)
    {
        var (body, bodyError) = await JsonBody.ReadObjectAsync(context.Request, cancellationToken);
        if (bodyError is not null)
        {
            return bodyError;
        }

        var (roleKeys, error) = CompanyStaffRequest.ReadRoles(body);
        if (roleKeys is null)
        {
            return ErrorHandling.Error(StatusCodes.Status400BadRequest, error!);
        }

        return Changed(context, await repository.SetRolesAsync(tenant.Id, Actor(context), membershipId, roleKeys, cancellationToken));
    }

    private static async Task<IResult> SetStatusAsync(
        string membershipId, HttpContext context, RequestTenant tenant, ICompanyStaffRepository repository, CancellationToken cancellationToken)
    {
        var (body, bodyError) = await JsonBody.ReadObjectAsync(context.Request, cancellationToken);
        if (bodyError is not null)
        {
            return bodyError;
        }

        var (status, error) = CompanyStaffRequest.ReadStatus(body);
        if (status is null)
        {
            return ErrorHandling.Error(StatusCodes.Status400BadRequest, error!);
        }

        return Changed(context, await repository.SetStatusAsync(tenant.Id, Actor(context), membershipId, status, cancellationToken));
    }

    private static async Task<IResult> SetBranchesAsync(
        string membershipId, HttpContext context, RequestTenant tenant, ICompanyStaffRepository repository, CancellationToken cancellationToken)
    {
        var (body, bodyError) = await JsonBody.ReadObjectAsync(context.Request, cancellationToken);
        if (bodyError is not null)
        {
            return bodyError;
        }

        var (branchIds, error) = CompanyStaffRequest.ReadBranches(body);
        if (branchIds is null)
        {
            return ErrorHandling.Error(StatusCodes.Status400BadRequest, error!);
        }

        return Changed(context, await repository.SetBranchesAsync(tenant.Id, Actor(context), membershipId, branchIds, cancellationToken));
    }

    private static StaffActor Actor(HttpContext context)
    {
        var staff = context.Staff();
        return new StaffActor(staff.MembershipId, staff.Has(Permissions.StaffOwnersManage), context.SignedInRecently());
    }

    private static IResult Changed(HttpContext context, StaffChange result) =>
        result.Status == StaffChangeStatus.Changed
            ? Results.Ok(new { member = Member(result.Member!, context.Staff().MembershipId) })
            : Refused(result.Status);

    private static IResult Refused(StaffChangeStatus status, string notFound = MemberNotFound) => status switch
    {
        StaffChangeStatus.NotFound => ErrorHandling.Error(StatusCodes.Status404NotFound, notFound),
        StaffChangeStatus.OwnersOnly => ErrorHandling.Error(StatusCodes.Status403Forbidden, OwnersOnly),
        StaffChangeStatus.Self => ErrorHandling.Error(StatusCodes.Status409Conflict, Self),
        StaffChangeStatus.AlreadyMember => ErrorHandling.Error(StatusCodes.Status409Conflict, AlreadyMember),
        StaffChangeStatus.PlatformStaff => ErrorHandling.Error(StatusCodes.Status409Conflict, PlatformStaff),
        StaffChangeStatus.RoleNotAllowed => ErrorHandling.Error(StatusCodes.Status400BadRequest, RoleNotAllowed),
        StaffChangeStatus.OwnerUnscoped => ErrorHandling.Error(StatusCodes.Status409Conflict, OwnerUnscoped),
        StaffChangeStatus.BranchNotFound => ErrorHandling.Error(StatusCodes.Status400BadRequest, BranchNotFound),
        // The admin app asks for the password (POST /auth/staff/reauthenticate) and sends the change again (ADR 19).
        StaffChangeStatus.RecentSignInRequired => ErrorHandling.Error(StatusCodes.Status403Forbidden, RecentSignInRequired, "recent_sign_in_required"),
        _ => throw new InvalidOperationException($"Unknown staff change status {status}"),
    };

    private static object Member(StaffMember member, string? me) => new
    {
        membership_id = member.MembershipId,
        user_id = member.UserId,
        member.Email,
        first_name = member.FirstName,
        last_name = member.LastName,
        member.Status,
        roles = member.Roles,
        branch_ids = member.BranchIds,
        is_you = string.Equals(member.MembershipId, me, StringComparison.Ordinal),
    };
}
