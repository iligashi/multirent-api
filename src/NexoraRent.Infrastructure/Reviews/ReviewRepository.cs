using Dapper;
using MySqlConnector;
using NexoraRent.Core.Reviews;
using NexoraRent.Infrastructure.Data;

namespace NexoraRent.Infrastructure.Reviews;

/// <summary>Mirrors <c>server/src/routes/reviews.routes.js</c> in the Express API.</summary>
public sealed class ReviewRepository(MySqlConnectionFactory connections) : IReviewRepository
{
    public async Task<ReviewResult> CreateAsync(string tenantId, string customerAccountId, NewReview review, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);

        var completed = await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT id FROM reservations WHERE tenant_id = @tenantId AND id = @reservationId AND customer_account_id = @customerAccountId AND status = 'completed'",
            new { tenantId, reservationId = review.ReservationId, customerAccountId }, cancellationToken: cancellationToken));
        if (completed is null)
        {
            return new ReviewResult(ReviewOutcome.ReservationNotCompleted, null);
        }

        var id = Guid.NewGuid().ToString();
        try
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "INSERT INTO reviews (id, tenant_id, customer_account_id, reservation_id, rating, comment) VALUES (@id, @tenantId, @customerAccountId, @reservationId, @rating, @comment)",
                new { id, tenantId, customerAccountId, reservationId = review.ReservationId, rating = review.Rating, comment = review.Comment },
                cancellationToken: cancellationToken));
        }
        catch (MySqlException exception) when (exception.ErrorCode == MySqlErrorCode.DuplicateKeyEntry)
        {
            // reviews.reservation_id is unique: one review per reservation.
            return new ReviewResult(ReviewOutcome.AlreadyReviewed, null);
        }

        var created = await connection.QuerySingleAsync<Review>(new CommandDefinition(
            """
            SELECT id, customer_account_id AS user_id, reservation_id, rating, comment, is_approved, admin_reply, replied_at, created_at
            FROM reviews WHERE tenant_id = @tenantId AND id = @id
            """,
            new { tenantId, id }, cancellationToken: cancellationToken));
        return new ReviewResult(ReviewOutcome.Created, created);
    }
}
