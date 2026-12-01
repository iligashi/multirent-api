using Dapper;
using NexoraRent.Core;
using NexoraRent.Core.Reviews;
using NexoraRent.Infrastructure.Data;

namespace NexoraRent.Infrastructure.Reviews;

/// <summary>Mirrors <c>server/src/routes/admin.reviews.routes.js</c> in the Express API.</summary>
public sealed class AdminReviewRepository(MySqlConnectionFactory connections) : IAdminReviewRepository
{
    private const string SelectReview =
        "SELECT id, customer_account_id AS user_id, reservation_id, rating, comment, is_approved, admin_reply, replied_at, created_at FROM reviews WHERE tenant_id = @tenantId AND id = @id";

    public async Task<AdminReviewPage> ListAsync(string tenantId, ReviewStatusFilter status, Paging paging, CancellationToken cancellationToken)
    {
        // Fixed SQL per filter value; nothing from the request is put into the statement.
        var where = status switch
        {
            ReviewStatusFilter.Pending => "WHERE rv.tenant_id = @tenantId AND rv.is_approved = false",
            ReviewStatusFilter.Approved => "WHERE rv.tenant_id = @tenantId AND rv.is_approved = true",
            _ => "WHERE rv.tenant_id = @tenantId",
        };

        await using var connection = await connections.OpenAsync(cancellationToken);

        var reviews = await connection.QueryAsync<AdminReview>(new CommandDefinition(
            $"""
            SELECT rv.id, rv.customer_account_id AS user_id, rv.reservation_id, rv.rating, rv.comment, rv.is_approved,
                   rv.admin_reply, rv.replied_at, rv.created_at,
                   u.first_name, u.last_name,
                   res.reservation_no,
                   c.brand, c.model
            FROM reviews rv
            LEFT JOIN customer_accounts u ON u.tenant_id = rv.tenant_id AND u.id = rv.customer_account_id
            LEFT JOIN reservations res ON res.tenant_id = rv.tenant_id AND res.id = rv.reservation_id
            LEFT JOIN cars c ON c.tenant_id = res.tenant_id AND c.id = res.car_id
            {where}
            ORDER BY rv.created_at DESC
            LIMIT @Limit OFFSET @Offset
            """,
            new { tenantId, paging.Limit, paging.Offset }, cancellationToken: cancellationToken));

        var total = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            $"SELECT COUNT(*) FROM reviews rv {where}", new { tenantId }, cancellationToken: cancellationToken));

        return new AdminReviewPage([.. reviews], total);
    }

    public async Task<Review?> SetApprovedAsync(string tenantId, string id, bool approved, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE reviews SET is_approved = @approved WHERE tenant_id = @tenantId AND id = @id", new { tenantId, id, approved }, cancellationToken: cancellationToken));
        return await connection.QuerySingleOrDefaultAsync<Review>(new CommandDefinition(SelectReview, new { tenantId, id }, cancellationToken: cancellationToken));
    }

    public async Task<Review?> ReplyAsync(string tenantId, string id, string reply, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE reviews SET admin_reply = @reply, replied_at = NOW() WHERE tenant_id = @tenantId AND id = @id", new { tenantId, id, reply }, cancellationToken: cancellationToken));
        return await connection.QuerySingleOrDefaultAsync<Review>(new CommandDefinition(SelectReview, new { tenantId, id }, cancellationToken: cancellationToken));
    }

    public async Task<bool> DeleteAsync(string tenantId, string id, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        var deleted = await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM reviews WHERE tenant_id = @tenantId AND id = @id", new { tenantId, id }, cancellationToken: cancellationToken));
        return deleted > 0;
    }
}
