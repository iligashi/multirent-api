using System.Text.Json;
using Dapper;
using MySqlConnector;
using NexoraRent.Core.Platform;
using NexoraRent.Core.Tenancy;
using NexoraRent.Core.Users;
using NexoraRent.Infrastructure.Billing;
using NexoraRent.Infrastructure.Data;

namespace NexoraRent.Infrastructure.Platform;

/// <summary>
/// Company management of ADR 9. Every write locks the tenant row it changes and records its
/// <c>platform_audit_events</c> row in the same transaction: without the row there is no change.
/// </summary>
public sealed class PlatformCompanyRepository(MySqlConnectionFactory connections) : IPlatformCompanyRepository
{
    private static readonly int InvitationHours = (int)OwnerInvitationTokens.Lifetime.TotalHours;

    public async Task<IReadOnlyList<CompanySummary>> ListAsync(CancellationToken cancellationToken)
    {
        // Five queries for every company at once, not five per company.
        const string sql = """
            SELECT id, slug, name, status, created_at FROM tenants ORDER BY created_at, slug;
            SELECT id, tenant_id, slug, name, status FROM brands ORDER BY name, slug;
            SELECT tenant_id, host FROM tenant_domains WHERE verified_at IS NOT NULL ORDER BY host;
            SELECT m.tenant_id, u.email
            FROM tenant_memberships m
            JOIN membership_role_assignments a ON a.tenant_id = m.tenant_id AND a.membership_id = m.id AND a.role_key = @owner
            JOIN users u ON u.id = m.user_id
            WHERE m.status = 'active'
            ORDER BY u.email;
            SELECT tenant_id, email, expires_at FROM tenant_invitations
            WHERE role_key = @owner AND accepted_at IS NULL AND revoked_at IS NULL AND expires_at > UTC_TIMESTAMP()
            ORDER BY created_at DESC;
            """;

        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var results = await connection.QueryMultipleAsync(new CommandDefinition(
            sql, new { owner = TenantRoles.Owner }, cancellationToken: cancellationToken));

        var tenants = (await results.ReadAsync<TenantRow>()).ToList();
        var brands = (await results.ReadAsync<BrandRow>()).ToLookup(row => row.TenantId, StringComparer.Ordinal);
        var domains = (await results.ReadAsync<(string TenantId, string Host)>()).ToLookup(row => row.TenantId, row => row.Host, StringComparer.Ordinal);
        var owners = (await results.ReadAsync<(string TenantId, string Email)>()).ToLookup(row => row.TenantId, row => row.Email, StringComparer.Ordinal);
        var invitations = (await results.ReadAsync<(string TenantId, string Email, DateTime ExpiresAt)>())
            .GroupBy(row => row.TenantId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

        return tenants.Select(tenant => new CompanySummary(
                tenant.Id,
                tenant.Slug,
                tenant.Name,
                tenant.Status,
                tenant.CreatedAt,
                brands[tenant.Id].Select(brand => new CompanyBrand(brand.Id, brand.Slug, brand.Name, brand.Status)).ToList(),
                domains[tenant.Id].ToList(),
                owners[tenant.Id].ToList(),
                invitations.TryGetValue(tenant.Id, out var invitation)
                    ? new CompanyOwnerInvitation(invitation.Email, DateTime.SpecifyKind(invitation.ExpiresAt, DateTimeKind.Utc))
                    : null))
            .ToList();
    }

    public async Task<CompanyCreate> CreateAsync(PlatformActor actor, NewCompany company, string invitationTokenHash, CancellationToken cancellationToken)
    {
        var tenantId = Guid.NewGuid().ToString();
        var host = TenantSlugs.PlatformHost(company.Slug);

        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (await IsPlatformStaffAsync(connection, transaction, company.OwnerEmail, cancellationToken))
        {
            return new CompanyCreate(CompanyCreateStatus.OwnerIsPlatformStaff);
        }

        try
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO tenants (id, slug, name, status) VALUES (@tenantId, @Slug, @Name, 'trial');
                INSERT INTO legal_entities (id, tenant_id, legal_name, country, currency)
                  VALUES (@legalEntityId, @tenantId, @LegalName, @Country, @Currency);
                INSERT INTO brands (id, tenant_id, legal_entity_id, slug, name)
                  VALUES (@brandId, @tenantId, @legalEntityId, @Slug, @Name);
                INSERT INTO tenant_domains (id, tenant_id, brand_id, host, kind, verified_at)
                  VALUES (@domainId, @tenantId, @brandId, @host, 'platform_subdomain', UTC_TIMESTAMP());
                """,
                new
                {
                    tenantId,
                    company.Slug,
                    company.Name,
                    company.LegalName,
                    company.Country,
                    company.Currency,
                    legalEntityId = Guid.NewGuid().ToString(),
                    brandId = Guid.NewGuid().ToString(),
                    domainId = Guid.NewGuid().ToString(),
                    host,
                },
                transaction, cancellationToken: cancellationToken));
        }
        catch (MySqlException exception) when (exception.ErrorCode == MySqlErrorCode.DuplicateKeyEntry)
        {
            // The slug or its host is taken; disposing the transaction rolls back what was inserted.
            return new CompanyCreate(CompanyCreateStatus.SlugTaken);
        }

        // Its 14-day trial of MultiRent (ADR 21).
        await BillingRepository.StartTrialAsync(connection, transaction, tenantId, cancellationToken);
        await InviteAsync(connection, transaction, actor, tenantId, company.OwnerEmail, invitationTokenHash, cancellationToken);
        await AuditAsync(connection, transaction, actor, "tenant.create", tenantId, reason: null,
            new { slug = company.Slug, name = company.Name, host, owner_email = company.OwnerEmail, status = TenantStatuses.Trial }, cancellationToken);

        await transaction.CommitAsync(cancellationToken);
        return new CompanyCreate(CompanyCreateStatus.Created, tenantId);
    }

    public async Task<CompanyChange> InviteOwnerAsync(
        PlatformActor actor, string tenantId, string email, string invitationTokenHash, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var tenant = await LockTenantAsync(connection, transaction, tenantId, cancellationToken);
        if (tenant is null)
        {
            return new CompanyChange(CompanyChangeStatus.NotFound);
        }

        if (tenant.Status == TenantStatuses.Closed)
        {
            return new CompanyChange(CompanyChangeStatus.WrongStatus, tenant.Status);
        }

        if (await IsPlatformStaffAsync(connection, transaction, email, cancellationToken))
        {
            return new CompanyChange(CompanyChangeStatus.OwnerIsPlatformStaff, tenant.Status);
        }

        var revoked = await RevokeOpenInvitationsAsync(connection, transaction, tenantId, cancellationToken);
        await InviteAsync(connection, transaction, actor, tenantId, email, invitationTokenHash, cancellationToken);
        await AuditAsync(connection, transaction, actor, "tenant.invite_owner", tenantId, reason: null,
            new { owner_email = email, revoked_invitations = revoked }, cancellationToken);

        await transaction.CommitAsync(cancellationToken);
        return new CompanyChange(CompanyChangeStatus.Changed, tenant.Status);
    }

    public async Task<CompanyChange> ChangeStatusAsync(
        PlatformActor actor, string tenantId, TenantTransition transition, string reason, string? confirmSlug, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var tenant = await LockTenantAsync(connection, transaction, tenantId, cancellationToken);
        if (tenant is null)
        {
            return new CompanyChange(CompanyChangeStatus.NotFound);
        }

        if (confirmSlug is not null && !string.Equals(confirmSlug, tenant.Slug, StringComparison.Ordinal))
        {
            return new CompanyChange(CompanyChangeStatus.SlugMismatch, tenant.Status);
        }

        if (!transition.From.Contains(tenant.Status, StringComparer.Ordinal))
        {
            return new CompanyChange(CompanyChangeStatus.WrongStatus, tenant.Status);
        }

        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE tenants SET status = @to WHERE id = @tenantId",
            new { to = transition.To, tenantId }, transaction, cancellationToken: cancellationToken));

        // A closed company takes no new owner.
        var revoked = transition.To == TenantStatuses.Closed
            ? await RevokeOpenInvitationsAsync(connection, transaction, tenantId, cancellationToken)
            : 0;

        await AuditAsync(connection, transaction, actor, transition.Action, tenantId, reason,
            new { from = tenant.Status, to = transition.To, revoked_invitations = revoked }, cancellationToken);

        await transaction.CommitAsync(cancellationToken);
        return new CompanyChange(CompanyChangeStatus.Changed, transition.To);
    }

    public async Task<InvitationAccept> AcceptInvitationAsync(
        string invitationTokenHash, AcceptInvitationInput input, IPasswordHasher passwords, string requestId, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        // Locked, so two requests with one token cannot both use it.
        var invitation = await connection.QuerySingleOrDefaultAsync<InvitationRow>(new CommandDefinition("""
            SELECT i.id, i.tenant_id, i.email, i.role_key, t.slug AS tenant_slug, t.name AS tenant_name
            FROM tenant_invitations i
            JOIN tenants t ON t.id = i.tenant_id
            WHERE i.token_hash = @invitationTokenHash AND i.accepted_at IS NULL AND i.revoked_at IS NULL
              AND i.expires_at > UTC_TIMESTAMP() AND t.status IN ('trial', 'active')
            FOR UPDATE
            """, new { invitationTokenHash }, transaction, cancellationToken: cancellationToken));
        if (invitation is null)
        {
            return new InvitationAccept(InvitationAcceptStatus.Invalid);
        }

        var user = await connection.QuerySingleOrDefaultAsync<UserRow>(new CommandDefinition(
            "SELECT id, password_hash FROM users WHERE email = @Email FOR UPDATE",
            new { invitation.Email }, transaction, cancellationToken: cancellationToken));

        // Checked again here: the account may have been given a platform role since it was invited.
        if (await IsPlatformStaffAsync(connection, transaction, invitation.Email, cancellationToken))
        {
            return new InvitationAccept(InvitationAcceptStatus.PlatformStaff);
        }

        string userId;
        if (user is not null)
        {
            // The account is someone's already: only its password joins it to the company.
            if (!passwords.Verify(input.Password, user.PasswordHash))
            {
                return new InvitationAccept(InvitationAcceptStatus.WrongPassword);
            }

            userId = user.Id;
        }
        else
        {
            if (input.FirstName is not { Length: > 0 } || input.LastName is not { Length: > 0 } || input.Password.Length < CompanyRequest.MinNewPasswordLength)
            {
                return new InvitationAccept(InvitationAcceptStatus.DetailsRequired);
            }

            userId = Guid.NewGuid().ToString();
            await connection.ExecuteAsync(new CommandDefinition(
                "INSERT INTO users (id, email, password_hash, first_name, last_name) VALUES (@userId, @Email, @hash, @FirstName, @LastName)",
                new { userId, invitation.Email, hash = passwords.Hash(input.Password), input.FirstName, input.LastName },
                transaction, cancellationToken: cancellationToken));
        }

        var membership = await connection.QuerySingleOrDefaultAsync<MembershipRow>(new CommandDefinition(
            "SELECT id, status FROM tenant_memberships WHERE tenant_id = @TenantId AND user_id = @userId FOR UPDATE",
            new { invitation.TenantId, userId }, transaction, cancellationToken: cancellationToken));
        // Branches the invitation limits its member to (ADR 23); none means the whole company.
        var branchIds = (await connection.QueryAsync<string>(new CommandDefinition(
            "SELECT branch_id FROM invitation_branch_scopes WHERE tenant_id = @TenantId AND invitation_id = @Id",
            new { invitation.TenantId, invitation.Id }, transaction, cancellationToken: cancellationToken))).AsList();
        if (branchIds.Count > 0 && membership?.Status == "active")
        {
            return new InvitationAccept(InvitationAcceptStatus.AlreadyMember);
        }

        var membershipId = membership?.Id;
        if (membershipId is null)
        {
            membershipId = Guid.NewGuid().ToString();
            await connection.ExecuteAsync(new CommandDefinition(
                "INSERT INTO tenant_memberships (id, tenant_id, user_id, status) VALUES (@membershipId, @TenantId, @userId, 'active')",
                new { membershipId, invitation.TenantId, userId }, transaction, cancellationToken: cancellationToken));
        }
        else
        {
            // Someone who was removed comes back with only the invitation's role and no branch
            // limits of before (ADR 17); an active member keeps theirs and gains the role.
            var reset = membership!.Status == "active"
                ? string.Empty
                : """
                  DELETE FROM membership_role_assignments WHERE tenant_id = @TenantId AND membership_id = @membershipId;
                  DELETE FROM membership_branch_scopes WHERE tenant_id = @TenantId AND membership_id = @membershipId;
                  """;
            await connection.ExecuteAsync(new CommandDefinition(
                reset + "UPDATE tenant_memberships SET status = 'active', permissions_version = permissions_version + 1 WHERE tenant_id = @TenantId AND id = @membershipId",
                new { membershipId, invitation.TenantId }, transaction, cancellationToken: cancellationToken));
        }

        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT IGNORE INTO membership_role_assignments (tenant_id, membership_id, role_key) VALUES (@TenantId, @membershipId, @RoleKey);
            UPDATE tenant_invitations SET accepted_at = UTC_TIMESTAMP() WHERE tenant_id = @TenantId AND id = @Id;
            """,
            new { invitation.TenantId, membershipId, invitation.RoleKey, invitation.Id }, transaction, cancellationToken: cancellationToken));

        // Only a new or returning member reaches here with branches, so they start with exactly these.
        await connection.ExecuteAsync(new CommandDefinition(
            "INSERT INTO membership_branch_scopes (tenant_id, membership_id, branch_id) VALUES (@TenantId, @membershipId, @branchId)",
            branchIds.Select(branchId => new { invitation.TenantId, membershipId, branchId }), transaction, cancellationToken: cancellationToken));

        await AuditAsync(connection, transaction, new PlatformActor(userId, requestId), "tenant_invitation.accept", invitation.TenantId, reason: null,
            new { invitation_id = invitation.Id, role_key = invitation.RoleKey, branch_ids = branchIds, account_created = user is null }, cancellationToken);

        await transaction.CommitAsync(cancellationToken);
        return new InvitationAccept(InvitationAcceptStatus.Accepted, invitation.TenantId, invitation.TenantSlug, invitation.TenantName);
    }

    /// <summary>
    /// True when <paramref name="email"/> is the account of someone with a platform role. Platform
    /// staff reach a company only through support sessions (ADR 9), which are time-limited, audited
    /// and keep read mode away from documents; owning the company would skip all of that, so they
    /// are never invited as its owner (security review, December 2026).
    /// </summary>
    private static async Task<bool> IsPlatformStaffAsync(
        MySqlConnection connection, MySqlTransaction transaction, string email, CancellationToken cancellationToken) =>
        await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (
              SELECT 1 FROM users u JOIN platform_staff_assignments a ON a.user_id = u.id WHERE u.email = @email)
            """, new { email }, transaction, cancellationToken: cancellationToken));

    private static async Task<TenantRow?> LockTenantAsync(MySqlConnection connection, MySqlTransaction transaction, string tenantId, CancellationToken cancellationToken) =>
        await connection.QuerySingleOrDefaultAsync<TenantRow>(new CommandDefinition(
            "SELECT id, slug, name, status, created_at FROM tenants WHERE id = @tenantId FOR UPDATE",
            new { tenantId }, transaction, cancellationToken: cancellationToken));

    private static async Task<int> RevokeOpenInvitationsAsync(MySqlConnection connection, MySqlTransaction transaction, string tenantId, CancellationToken cancellationToken) =>
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE tenant_invitations SET revoked_at = UTC_TIMESTAMP()
            WHERE tenant_id = @tenantId AND role_key = @owner AND accepted_at IS NULL AND revoked_at IS NULL
            """,
            new { tenantId, owner = TenantRoles.Owner }, transaction, cancellationToken: cancellationToken));

    private static async Task InviteAsync(
        MySqlConnection connection, MySqlTransaction transaction, PlatformActor actor, string tenantId, string email, string tokenHash, CancellationToken cancellationToken) =>
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO tenant_invitations (id, tenant_id, email, role_key, token_hash, invited_by, expires_at)
            VALUES (@id, @tenantId, @email, @owner, @tokenHash, @UserId, UTC_TIMESTAMP() + INTERVAL @hours HOUR)
            """,
            new { id = Guid.NewGuid().ToString(), tenantId, email, owner = TenantRoles.Owner, tokenHash, actor.UserId, hours = InvitationHours },
            transaction, cancellationToken: cancellationToken));

    private static async Task AuditAsync(
        MySqlConnection connection, MySqlTransaction transaction, PlatformActor actor, string action, string tenantId, string? reason, object summary,
        CancellationToken cancellationToken) =>
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO platform_audit_events (request_id, actor_user_id, action, target_tenant_id, target_id, reason, change_summary)
            VALUES (@RequestId, @UserId, @action, @tenantId, @tenantId, @reason, @summary)
            """,
            new { actor.RequestId, actor.UserId, action, tenantId, reason, summary = JsonSerializer.Serialize(summary) },
            transaction, cancellationToken: cancellationToken));

    private sealed class MembershipRow
    {
        public string Id { get; init; } = string.Empty;
        public string Status { get; init; } = string.Empty;
    }

    private sealed class TenantRow
    {
        public string Id { get; init; } = string.Empty;
        public string Slug { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public string Status { get; init; } = string.Empty;
        public DateTime CreatedAt { get; init; }
    }

    private sealed class BrandRow
    {
        public string Id { get; init; } = string.Empty;
        public string TenantId { get; init; } = string.Empty;
        public string Slug { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public string Status { get; init; } = string.Empty;
    }

    private sealed class UserRow
    {
        public string Id { get; init; } = string.Empty;
        public string PasswordHash { get; init; } = string.Empty;
    }

    private sealed class InvitationRow
    {
        public string Id { get; init; } = string.Empty;
        public string TenantId { get; init; } = string.Empty;
        public string Email { get; init; } = string.Empty;
        public string RoleKey { get; init; } = string.Empty;
        public string TenantSlug { get; init; } = string.Empty;
        public string TenantName { get; init; } = string.Empty;
    }
}
