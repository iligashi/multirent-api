using NexoraRent.Core.Reservations;

namespace NexoraRent.Core.AdminOverview;

/// <summary>Bookings and revenue in one month (<c>month</c> is <c>YYYY-MM-01</c>).</summary>
public sealed record MonthRevenue
{
    public required string Month { get; init; }
    public decimal? Revenue { get; init; }
    public int Bookings { get; init; }
}

/// <summary>A month of <c>GET /admin/revenue</c>, with the average rental length.</summary>
public sealed record RevenueMonth
{
    public required string Month { get; init; }
    public decimal? Revenue { get; init; }
    public int Bookings { get; init; }
    public decimal? AvgDays { get; init; }
}

public sealed record StatusCount
{
    public required string Status { get; init; }
    public int Count { get; init; }
}

public sealed record CategoryRevenue
{
    public required string Category { get; init; }
    public decimal? Revenue { get; init; }
    public int Bookings { get; init; }
}

public sealed record TopCar
{
    public required string Brand { get; init; }
    public required string Model { get; init; }
    public decimal? Revenue { get; init; }
    public int Bookings { get; init; }
}

/// <summary>The body of <c>GET /admin/dashboard</c>.</summary>
public sealed record Dashboard(
    decimal RevenueThisMonth,
    int ActiveReservations,
    int AvailableCars,
    int NewCustomers,
    IReadOnlyList<MonthRevenue> RevenueChart,
    IReadOnlyList<StatusCount> StatusDistribution);

/// <summary>The body of <c>GET /admin/revenue</c>.</summary>
public sealed record RevenueReport(IReadOnlyList<RevenueMonth> Overview, IReadOnlyList<CategoryRevenue> ByCategory, IReadOnlyList<TopCar> TopCars);

/// <summary>The periods <c>GET /admin/revenue</c> takes, as SQL intervals; anything else is 12 months.</summary>
public static class RevenuePeriods
{
    public const string Default = "12 MONTH";

    private static readonly Dictionary<string, string> Intervals = new(StringComparer.Ordinal)
    {
        ["7d"] = "7 DAY",
        ["30d"] = "30 DAY",
        ["90d"] = "90 DAY",
        ["12m"] = Default,
    };

    /// <summary>One of four constant intervals, never the request's text.</summary>
    public static string Interval(string? period) =>
        period is not null && Intervals.TryGetValue(period, out var interval) ? interval : Default;

    /// <summary>Whether <paramref name="interval"/> is one of the constant intervals.</summary>
    public static bool IsInterval(string interval) => Intervals.ContainsValue(interval);
}

/// <summary>A customer in <c>GET /admin/customers</c>, with their booking totals.</summary>
public sealed record CustomerSummary
{
    public required string Id { get; init; }
    public string? FirstName { get; init; }
    public string? LastName { get; init; }
    public string? Email { get; init; }
    public string? Phone { get; init; }
    public DateTime? CreatedAt { get; init; }
    public int TotalBookings { get; init; }
    public decimal TotalSpent { get; init; }
    public DateTime? LastBooking { get; init; }
}

/// <summary>A reservation in a customer's history, with the car's brand and model.</summary>
public sealed record CustomerReservation : Reservation
{
    public string? Brand { get; init; }
    public string? Model { get; init; }
}

/// <summary>The body of <c>GET /admin/customers/:id</c>.</summary>
public sealed record CustomerProfile
{
    public required string Id { get; init; }
    public string? FirstName { get; init; }
    public string? LastName { get; init; }
    public string? Email { get; init; }
    public string? Phone { get; init; }
    public DateTime? CreatedAt { get; init; }
    public IReadOnlyList<CustomerReservation> Reservations { get; init; } = [];
}

/// <summary>Mirrors the dashboard, revenue and customer routes of <c>server/src/routes/admin.routes.js</c>.</summary>
public interface IAdminOverviewRepository
{
    /// <param name="branchIds">
    /// A scoped member's branches (ADR 18): bookings picked up or returned there, cars based there, and new
    /// customers who booked there; null for the whole company.
    /// </param>
    Task<Dashboard> DashboardAsync(string tenantId, IReadOnlyList<string>? branchIds, CancellationToken cancellationToken);

    /// <param name="interval">One of the intervals of <see cref="RevenuePeriods"/>.</param>
    Task<RevenueReport> RevenueAsync(string tenantId, string interval, CancellationToken cancellationToken);

    /// <param name="search">Matched against the full name and the email; null lists everyone.</param>
    Task<IReadOnlyList<CustomerSummary>> ListCustomersAsync(string tenantId, string? search, Paging paging, CancellationToken cancellationToken);

    /// <summary>A customer and their reservations, newest first; null when there is no such customer.</summary>
    Task<CustomerProfile?> GetCustomerAsync(string tenantId, string id, CancellationToken cancellationToken);
}
