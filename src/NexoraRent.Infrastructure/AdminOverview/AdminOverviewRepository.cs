using Dapper;
using NexoraRent.Core;
using NexoraRent.Core.AdminOverview;
using NexoraRent.Infrastructure.Data;

namespace NexoraRent.Infrastructure.AdminOverview;

/// <summary>Mirrors the dashboard, revenue and customer routes of <c>server/src/routes/admin.routes.js</c>.</summary>
public sealed class AdminOverviewRepository(MySqlConnectionFactory connections) : IAdminOverviewRepository
{
    private const string Earning = "('confirmed', 'completed', 'active')";

    /// <summary>A tenant's customers are its <c>customer_accounts</c> (ADR 4).</summary>
    private static class CustomerSql
    {
        public const string NewThisMonth =
            "SELECT COUNT(*) FROM customer_accounts WHERE tenant_id = @tenantId AND created_at >= DATE_FORMAT(NOW(), '%Y-%m-01')";
    }

    public async Task<Dashboard> DashboardAsync(string tenantId, IReadOnlyList<string>? branchIds, CancellationToken cancellationToken)
    {
        // A scoped member's figures cover only their branches (ADR 18).
        var bookings = branchIds is null ? "" : $"AND {BranchScopeSql.Reservation("r")}";
        var carScope = branchIds is null ? "" : $"AND {BranchScopeSql.Car("c")}";
        var newCustomers = branchIds is null
            ? CustomerSql.NewThisMonth
            : $"""
              {CustomerSql.NewThisMonth}
                AND EXISTS (SELECT 1 FROM reservations r
                            WHERE r.tenant_id = customer_accounts.tenant_id AND r.customer_account_id = customer_accounts.id {bookings})
              """;

        await using var connection = await connections.OpenAsync(cancellationToken);

        // One round trip for the six figures Express fetches with six queries.
        await using var results = await connection.QueryMultipleAsync(new CommandDefinition(
            $"""
            SELECT COALESCE(SUM(total_price), 0) FROM reservations r
            WHERE tenant_id = @tenantId AND status IN {Earning} AND created_at >= DATE_FORMAT(NOW(), '%Y-%m-01') {bookings};
            SELECT COUNT(*) FROM reservations r WHERE tenant_id = @tenantId AND status IN ('confirmed', 'active') {bookings};
            SELECT COUNT(*) FROM cars c WHERE tenant_id = @tenantId AND is_available = true {carScope};
            {newCustomers};
            SELECT DATE_FORMAT(created_at, '%Y-%m-01') AS month, SUM(total_price) AS revenue, COUNT(*) AS bookings
            FROM reservations r
            WHERE tenant_id = @tenantId AND status IN {Earning} AND created_at >= NOW() - INTERVAL 12 MONTH {bookings}
            GROUP BY month ORDER BY month;
            SELECT status, COUNT(*) AS count FROM reservations r WHERE tenant_id = @tenantId {bookings} GROUP BY status ORDER BY status;
            """,
            new { tenantId, branchIds = BranchScopeSql.Parameter(branchIds) },
            cancellationToken: cancellationToken));

        var revenue = await results.ReadSingleAsync<decimal>();
        var active = await results.ReadSingleAsync<int>();
        var cars = await results.ReadSingleAsync<int>();
        var customers = await results.ReadSingleAsync<int>();
        var chart = await results.ReadAsync<MonthRevenue>();
        var statuses = await results.ReadAsync<StatusCount>();
        return new Dashboard(revenue, active, cars, customers, [.. chart], [.. statuses]);
    }

    public async Task<RevenueReport> RevenueAsync(string tenantId, string interval, CancellationToken cancellationToken)
    {
        // The interval is one of the constants of RevenuePeriods, never request text.
        if (!RevenuePeriods.IsInterval(interval))
        {
            throw new ArgumentOutOfRangeException(nameof(interval), interval, "Not a revenue period");
        }

        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var results = await connection.QueryMultipleAsync(new CommandDefinition(
            $"""
            SELECT DATE_FORMAT(created_at, '%Y-%m-01') AS month, SUM(total_price) AS revenue, COUNT(*) AS bookings,
                   AVG(total_days) AS avg_days
            FROM reservations
            WHERE tenant_id = @tenantId AND status IN {Earning} AND created_at >= NOW() - INTERVAL {interval}
            GROUP BY month ORDER BY month;
            SELECT c.category, SUM(r.total_price) AS revenue, COUNT(*) AS bookings
            FROM reservations r JOIN cars c ON c.tenant_id = r.tenant_id AND c.id = r.car_id
            WHERE r.tenant_id = @tenantId AND r.status IN {Earning} AND r.created_at >= NOW() - INTERVAL {interval}
            GROUP BY c.category ORDER BY revenue DESC, c.category;
            SELECT c.brand, c.model, SUM(r.total_price) AS revenue, COUNT(*) AS bookings
            FROM reservations r JOIN cars c ON c.tenant_id = r.tenant_id AND c.id = r.car_id
            WHERE r.tenant_id = @tenantId AND r.status IN {Earning} AND r.created_at >= NOW() - INTERVAL {interval}
            GROUP BY c.id, c.brand, c.model ORDER BY revenue DESC, c.id LIMIT 10;
            """,
            new { tenantId },
            cancellationToken: cancellationToken));

        var overview = await results.ReadAsync<RevenueMonth>();
        var byCategory = await results.ReadAsync<CategoryRevenue>();
        var topCars = await results.ReadAsync<TopCar>();
        return new RevenueReport([.. overview], [.. byCategory], [.. topCars]);
    }

    public async Task<IReadOnlyList<CustomerSummary>> ListCustomersAsync(string tenantId, string? search, Paging paging, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(paging);
        var filter = search is null ? "" : "AND (CONCAT(u.first_name, ' ', u.last_name) LIKE @pattern OR u.email LIKE @pattern)";

        await using var connection = await connections.OpenAsync(cancellationToken);

        // The id breaks ties between customers who signed up in the same second.
        var rows = await connection.QueryAsync<CustomerSummary>(new CommandDefinition(
            $"""
            SELECT u.id, u.first_name, u.last_name, u.email, u.phone, u.created_at,
                   COUNT(r.id) AS total_bookings,
                   COALESCE(SUM(r.total_price), 0) AS total_spent,
                   MAX(r.created_at) AS last_booking
            FROM customer_accounts u
            LEFT JOIN reservations r ON r.tenant_id = u.tenant_id AND r.customer_account_id = u.id
            WHERE u.tenant_id = @tenantId {filter}
            GROUP BY u.id
            ORDER BY u.created_at DESC, u.id
            LIMIT @Limit OFFSET @Offset
            """,
            new { tenantId, pattern = search is null ? null : SqlLike.Contains(search), paging.Limit, paging.Offset },
            cancellationToken: cancellationToken));
        return [.. rows];
    }

    public async Task<CustomerProfile?> GetCustomerAsync(string tenantId, string id, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        var customer = await connection.QuerySingleOrDefaultAsync<CustomerProfile>(new CommandDefinition(
            "SELECT id, first_name, last_name, email, phone, created_at FROM customer_accounts WHERE tenant_id = @tenantId AND id = @id",
            new { tenantId, id },
            cancellationToken: cancellationToken));
        if (customer is null)
        {
            return null;
        }

        var reservations = await connection.QueryAsync<CustomerReservation>(new CommandDefinition(
            $"""
            SELECT {ReservationSql.Columns}, c.brand, c.model
            FROM reservations r
            JOIN cars c ON c.tenant_id = r.tenant_id AND c.id = r.car_id
            WHERE r.tenant_id = @tenantId AND r.customer_account_id = @id
            ORDER BY r.created_at DESC, r.id
            """,
            new { tenantId, id },
            cancellationToken: cancellationToken));
        return customer with { Reservations = [.. reservations] };
    }
}
