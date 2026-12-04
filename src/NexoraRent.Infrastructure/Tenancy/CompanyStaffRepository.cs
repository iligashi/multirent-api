using Dapper;
using MySqlConnector;
using NexoraRent.Core.Platform;
using NexoraRent.Core.Tenancy;
using NexoraRent.Infrastructure.Data;

namespace NexoraRent.Infrastructure.Tenancy;

/// <summary>
/// A company's staff and invitations (ADR 17). Every change first locks the company's row, so staff
/// changes of one company run one at a time, and reads the actor's own roles again under that lock:
/// two owners demoting each other at once cannot both pass on what they were when their requests
/// began. It then checks the rules of <see cref="CompanyStaffRules"/> against the rows it locked and
/// bumps the membership's <c>permissions_version</c>.
/// </summary>
public sealed class CompanyStaffRepository(MySqlConnectionFactory connections) : ICompanyStaffRepository
{
    private static readonly int InvitationHours = (int)OwnerInvitationTokens.Lifetime.TotalHours;

    private const string MemberColumns = """
        SELECT m.id AS membership_id, m.user_id, u.email, u.first_name, u.last_name, m.status, a.role_key
        FROM tenant_memberships m
        JOIN users u ON u.id = m.user_id
        LEFT JOIN membership_role_assignments a ON a.tenant_id = m.tenant_id AND a.membership_id = m.id
        """;

    private const string OpenInvitation = "accepted_at IS NULL AND revoked_at IS NULL AND expires_at > UTC_TIMESTAMP()";

    public async Task<CompanyStaffList> ListAsync(string tenantId, CancellationToken cancellationToken)
    {
        var sql = $"""
            {MemberColumns}
            WHERE m.tenant_id = @tenantId AND m.status IN ('active', 'suspended')
            ORDER BY u.email, m.id, a.role_key;
            SELECT id, email, role_key, expires_at FROM tenant_invitations
            WHERE tenant_id = @tenantId AND {OpenInvitation}
            ORDER BY created_at DESC, id;
            SELECT membership_id, branch_id FROM membership_branch_scopes WHERE tenant_id = @tenantId ORDER BY membership_id, branch_id;
            """;

        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var results = await connection.QueryMultipleAsync(new CommandDefinition(sql, new { tenantId }, cancellationToken: cancellationToken));
        var rows = await results.ReadAsync<MemberRow>();
        var invitationRows = await results.ReadAsync<InvitationRow>();
        var members = Members(rows, Scopes(await results.ReadAsync<ScopeRow>()));
        var invitations = invitationRows.Select(row => row.ToInvitation()).ToList();
        return new CompanyStaffList(members, invitations);
    }

    public async Task<StaffInvite> InviteAsync(
        string tenantId, StaffActor actor, string invitedByUserId, string email, string roleKey, string tokenHash, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        // Also keeps two invitations to one email from both staying open.
        actor = await LockCompanyAsync(connection, transaction, tenantId, actor, cancellationToken);
        if (CompanyStaffRules.CheckInvitation(actor, roleKey) is not StaffChangeStatus.Changed and var refused)
        {
            return new StaffInvite(refused);
        }

        var facts = await connection.QuerySingleAsync<InviteFacts>(new CommandDefinition($"""
            SELECT
              EXISTS (SELECT 1 FROM users u JOIN platform_staff_assignments p ON p.user_id = u.id WHERE u.email = @email) AS platform_staff,
              EXISTS (SELECT 1 FROM tenant_memberships m JOIN users u ON u.id = m.user_id
                      WHERE m.tenant_id = @tenantId AND u.email = @email AND m.status IN ('active', 'suspended')) AS member,
              EXISTS (SELECT 1 FROM tenant_invitations
                      WHERE tenant_id = @tenantId AND email = @email AND role_key = @owner AND {OpenInvitation}) AS owner_invited
            """, new { tenantId, email, owner = TenantRoles.Owner }, transaction, cancellationToken: cancellationToken));

        if (facts.PlatformStaff != 0)
        {
            return new StaffInvite(StaffChangeStatus.PlatformStaff);
        }

        if (facts.Member != 0)
        {
            return new StaffInvite(StaffChangeStatus.AlreadyMember);
        }

        // Replacing an owner's invitation would take it back, which only owners may do, recently signed in.
        if (CompanyStaffRules.CheckOwner(actor, facts.OwnerInvited != 0) is not StaffChangeStatus.Changed and var ownerRefused)
        {
            return new StaffInvite(ownerRefused);
        }

        var id = Guid.NewGuid().ToString();
        await connection.ExecuteAsync(new CommandDefinition($"""
            UPDATE tenant_invitations SET revoked_at = UTC_TIMESTAMP() WHERE tenant_id = @tenantId AND email = @email AND {OpenInvitation};
            INSERT INTO tenant_invitations (id, tenant_id, email, role_key, token_hash, invited_by, expires_at)
            VALUES (@id, @tenantId, @email, @roleKey, @tokenHash, @invitedByUserId, UTC_TIMESTAMP() + INTERVAL @hours HOUR);
            """,
            new { id, tenantId, email, roleKey, tokenHash, invitedByUserId, hours = InvitationHours },
            transaction, cancellationToken: cancellationToken));

        var invitation = await connection.QuerySingleAsync<InvitationRow>(new CommandDefinition(
            "SELECT id, email, role_key, expires_at FROM tenant_invitations WHERE tenant_id = @tenantId AND id = @id",
            new { tenantId, id }, transaction, cancellationToken: cancellationToken));

        await transaction.CommitAsync(cancellationToken);
        return new StaffInvite(StaffChangeStatus.Changed, invitation.ToInvitation());
    }

    public async Task<StaffChangeStatus> RevokeInvitationAsync(string tenantId, StaffActor actor, string invitationId, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        actor = await LockCompanyAsync(connection, transaction, tenantId, actor, cancellationToken);

        var roleKey = await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
            $"SELECT role_key FROM tenant_invitations WHERE tenant_id = @tenantId AND id = @invitationId AND {OpenInvitation} FOR UPDATE",
            new { tenantId, invitationId }, transaction, cancellationToken: cancellationToken));
        if (roleKey is null)
        {
            return StaffChangeStatus.NotFound;
        }

        if (CompanyStaffRules.CheckInvitation(actor, roleKey) is not StaffChangeStatus.Changed and var refused)
        {
            return refused;
        }

        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE tenant_invitations SET revoked_at = UTC_TIMESTAMP() WHERE tenant_id = @tenantId AND id = @invitationId",
            new { tenantId, invitationId }, transaction, cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
        return StaffChangeStatus.Changed;
    }

    public async Task<StaffChange> SetRolesAsync(
        string tenantId, StaffActor actor, string membershipId, IReadOnlyList<string> roleKeys, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(roleKeys);
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        actor = await LockCompanyAsync(connection, transaction, tenantId, actor, cancellationToken);

        var current = await LockMemberAsync(connection, transaction, tenantId, membershipId, cancellationToken);
        if (current is null)
        {
            return new StaffChange(StaffChangeStatus.NotFound);
        }

        // The id as stored, not as sent: the self check must see the same row MySQL matched.
        membershipId = current.MembershipId;
        if (CompanyStaffRules.CheckChange(actor, membershipId, current.Roles, roleKeys) is not StaffChangeStatus.Changed and var refused)
        {
            return new StaffChange(refused);
        }

        if (!CompanyStaffRules.AreAllowed(roleKeys, current.Roles))
        {
            return new StaffChange(StaffChangeStatus.RoleNotAllowed);
        }

        // An owner always works across the whole company (ADR 18).
        var unscope = roleKeys.Contains(TenantRoles.Owner)
            ? "DELETE FROM membership_branch_scopes WHERE tenant_id = @tenantId AND membership_id = @membershipId;"
            : string.Empty;
        await connection.ExecuteAsync(new CommandDefinition($"""
            DELETE FROM membership_role_assignments WHERE tenant_id = @tenantId AND membership_id = @membershipId;
            {unscope}
            UPDATE tenant_memberships SET permissions_version = permissions_version + 1 WHERE tenant_id = @tenantId AND id = @membershipId;
            """, new { tenantId, membershipId }, transaction, cancellationToken: cancellationToken));
        await connection.ExecuteAsync(new CommandDefinition(
            "INSERT INTO membership_role_assignments (tenant_id, membership_id, role_key) VALUES (@tenantId, @membershipId, @roleKey)",
            roleKeys.Select(roleKey => new { tenantId, membershipId, roleKey }), transaction, cancellationToken: cancellationToken));

        var member = await ReadMemberAsync(connection, transaction, tenantId, membershipId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new StaffChange(StaffChangeStatus.Changed, member);
    }

    public async Task<StaffChange> SetStatusAsync(string tenantId, StaffActor actor, string membershipId, string status, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        actor = await LockCompanyAsync(connection, transaction, tenantId, actor, cancellationToken);

        var current = await LockMemberAsync(connection, transaction, tenantId, membershipId, cancellationToken);
        if (current is null)
        {
            return new StaffChange(StaffChangeStatus.NotFound);
        }

        membershipId = current.MembershipId;
        if (CompanyStaffRules.CheckChange(actor, membershipId, current.Roles, newRoles: null) is not StaffChangeStatus.Changed and var refused)
        {
            return new StaffChange(refused);
        }

        // A removed member keeps nothing: they come back only through a new invitation (ADR 17).
        var forget = status == CompanyStaffRules.Removed
            ? """
              DELETE FROM membership_role_assignments WHERE tenant_id = @tenantId AND membership_id = @membershipId;
              DELETE FROM membership_branch_scopes WHERE tenant_id = @tenantId AND membership_id = @membershipId;
              """
            : string.Empty;
        await connection.ExecuteAsync(new CommandDefinition($"""
            {forget}
            UPDATE tenant_memberships SET status = @status, permissions_version = permissions_version + 1
            WHERE tenant_id = @tenantId AND id = @membershipId;
            """, new { tenantId, membershipId, status }, transaction, cancellationToken: cancellationToken));

        var member = await ReadMemberAsync(connection, transaction, tenantId, membershipId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new StaffChange(StaffChangeStatus.Changed, member);
    }

    public async Task<StaffChange> SetBranchesAsync(
        string tenantId, StaffActor actor, string membershipId, IReadOnlyList<string> branchIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(branchIds);
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        actor = await LockCompanyAsync(connection, transaction, tenantId, actor, cancellationToken);

        var current = await LockMemberAsync(connection, transaction, tenantId, membershipId, cancellationToken);
        if (current is null)
        {
            return new StaffChange(StaffChangeStatus.NotFound);
        }

        membershipId = current.MembershipId;
        if (CompanyStaffRules.CheckScope(actor, membershipId, current.Roles, branchIds) is not StaffChangeStatus.Changed and var refused)
        {
            return new StaffChange(refused);
        }

        // The ids as stored, and every one a branch of this company. An array, which Dapper expands for IN.
        var stored = branchIds.Count == 0
            ? []
            : (await connection.QueryAsync<string>(new CommandDefinition(
                "SELECT id FROM branches WHERE tenant_id = @tenantId AND id IN @branchIds",
                new { tenantId, branchIds = branchIds.ToArray() }, transaction, cancellationToken: cancellationToken))).AsList();
        if (stored.Count != branchIds.Count)
        {
            return new StaffChange(StaffChangeStatus.BranchNotFound);
        }

        await connection.ExecuteAsync(new CommandDefinition("""
            DELETE FROM membership_branch_scopes WHERE tenant_id = @tenantId AND membership_id = @membershipId;
            UPDATE tenant_memberships SET permissions_version = permissions_version + 1 WHERE tenant_id = @tenantId AND id = @membershipId;
            """, new { tenantId, membershipId }, transaction, cancellationToken: cancellationToken));
        await connection.ExecuteAsync(new CommandDefinition(
            "INSERT INTO membership_branch_scopes (tenant_id, membership_id, branch_id) VALUES (@tenantId, @membershipId, @branchId)",
            stored.Select(branchId => new { tenantId, membershipId, branchId }), transaction, cancellationToken: cancellationToken));

        var member = await ReadMemberAsync(connection, transaction, tenantId, membershipId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new StaffChange(StaffChangeStatus.Changed, member);
    }

    /// <summary>
    /// Locks the company's row, then reads whether the actor may manage owners from their membership
    /// as it is now, under that lock. Every staff change takes the lock first, so none can change the
    /// actor's roles between this read and the end of the transaction.
    /// </summary>
    private static async Task<StaffActor> LockCompanyAsync(
        MySqlConnection connection, MySqlTransaction transaction, string tenantId, StaffActor actor, CancellationToken cancellationToken)
    {
        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT id FROM tenants WHERE id = @tenantId FOR UPDATE", new { tenantId }, transaction, cancellationToken: cancellationToken));
        if (actor.MembershipId is null)
        {
            return actor with { ManagesOwners = false };
        }

        var roles = await connection.QueryAsync<string>(new CommandDefinition("""
            SELECT a.role_key FROM tenant_memberships m
            JOIN membership_role_assignments a ON a.tenant_id = m.tenant_id AND a.membership_id = m.id
            WHERE m.tenant_id = @tenantId AND m.id = @MembershipId AND m.status = 'active'
            """, new { tenantId, actor.MembershipId }, transaction, cancellationToken: cancellationToken));
        return actor with { ManagesOwners = RolePermissions.For(roles).Contains(Permissions.StaffOwnersManage) };
    }

    /// <summary>An active or suspended member, locked with their role rows; null for a removed or unknown one.</summary>
    private static async Task<StaffMember?> LockMemberAsync(
        MySqlConnection connection, MySqlTransaction transaction, string tenantId, string membershipId, CancellationToken cancellationToken)
    {
        var exists = await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT id FROM tenant_memberships WHERE tenant_id = @tenantId AND id = @membershipId AND status IN ('active', 'suspended') FOR UPDATE",
            new { tenantId, membershipId }, transaction, cancellationToken: cancellationToken));
        if (exists is null)
        {
            return null;
        }

        await connection.ExecuteAsync(new CommandDefinition("""
            SELECT role_key FROM membership_role_assignments WHERE tenant_id = @tenantId AND membership_id = @membershipId FOR UPDATE;
            SELECT branch_id FROM membership_branch_scopes WHERE tenant_id = @tenantId AND membership_id = @membershipId FOR UPDATE;
            """, new { tenantId, membershipId }, transaction, cancellationToken: cancellationToken));
        return await ReadMemberAsync(connection, transaction, tenantId, membershipId, cancellationToken);
    }

    private static async Task<StaffMember> ReadMemberAsync(
        MySqlConnection connection, MySqlTransaction transaction, string tenantId, string membershipId, CancellationToken cancellationToken)
    {
        await using var results = await connection.QueryMultipleAsync(new CommandDefinition($"""
            {MemberColumns} WHERE m.tenant_id = @tenantId AND m.id = @membershipId ORDER BY a.role_key;
            SELECT membership_id, branch_id FROM membership_branch_scopes WHERE tenant_id = @tenantId AND membership_id = @membershipId ORDER BY branch_id;
            """, new { tenantId, membershipId }, transaction, cancellationToken: cancellationToken));
        var rows = await results.ReadAsync<MemberRow>();
        return Members(rows, Scopes(await results.ReadAsync<ScopeRow>())).Single();
    }

    private static ILookup<string, string> Scopes(IEnumerable<ScopeRow> rows) =>
        rows.ToLookup(row => row.MembershipId, row => row.BranchId, StringComparer.OrdinalIgnoreCase);

    private static List<StaffMember> Members(IEnumerable<MemberRow> rows, ILookup<string, string> scopes) =>
        rows.GroupBy(row => row.MembershipId, StringComparer.Ordinal)
            .Select(group =>
            {
                var first = group.First();
                return new StaffMember(
                    first.MembershipId, first.UserId, first.Email, first.FirstName, first.LastName, first.Status,
                    group.Select(row => row.RoleKey).OfType<string>().ToList(),
                    [.. scopes[first.MembershipId]]);
            })
            .ToList();

    private sealed class ScopeRow
    {
        public string MembershipId { get; init; } = string.Empty;
        public string BranchId { get; init; } = string.Empty;
    }

    private sealed class MemberRow
    {
        public string MembershipId { get; init; } = string.Empty;
        public string UserId { get; init; } = string.Empty;
        public string Email { get; init; } = string.Empty;
        public string? FirstName { get; init; }
        public string? LastName { get; init; }
        public string Status { get; init; } = string.Empty;
        public string? RoleKey { get; init; }
    }

    private sealed class InvitationRow
    {
        public string Id { get; init; } = string.Empty;
        public string Email { get; init; } = string.Empty;
        public string RoleKey { get; init; } = string.Empty;
        // A DATETIME written with UTC_TIMESTAMP(), so UTC whatever the session's time zone.
        public DateTime ExpiresAt { get; init; }

        public StaffInvitation ToInvitation() => new(Id, Email, RoleKey, DateTime.SpecifyKind(ExpiresAt, DateTimeKind.Utc));
    }

    private sealed class InviteFacts
    {
        // EXISTS comes back as a number.
        public long PlatformStaff { get; init; }
        public long Member { get; init; }
        public long OwnerInvited { get; init; }
    }
}
