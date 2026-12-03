using System.Text;
using Dapper;
using NexoraRent.Core.Cars;
using NexoraRent.Core.Reservations;
using NexoraRent.Infrastructure.Data;

namespace NexoraRent.Infrastructure.Cars;

/// <summary>
/// Read side of the cars API. The SQL mirrors <c>server/src/routes/cars.routes.js</c>
/// in the Express API so both services return the same data from the same tables.
/// </summary>
public sealed class CarRepository(MySqlConnectionFactory connections) : ICarRepository
{
    // A plain array, so Dapper expands "IN @statuses" into IN ('pending', ...).
    // An IReadOnlyList<string> would go through JsonStringListHandler and be sent as one JSON string.
    private static readonly string[] OccupyingStatuses = [.. ReservationStatuses.Occupying];

    private const string PrimaryImage =
        "(SELECT url FROM car_images WHERE tenant_id = c.tenant_id AND car_id = c.id ORDER BY is_primary DESC, sort_order ASC LIMIT 1)";

    // Ratings come from approved reviews on any reservation of the car.
    private const string RatingJoins = """
        LEFT JOIN reservations res ON res.tenant_id = c.tenant_id AND res.car_id = c.id
        LEFT JOIN reviews rv ON rv.tenant_id = c.tenant_id AND rv.reservation_id = res.id AND rv.is_approved = true
        """;

    // The storefront brand's price override (ADR 11). @brandId NULL matches no row, so a request
    // without a brand gets the car's own prices.
    private const string BrandPriceJoin =
        "LEFT JOIN brand_car_prices bp ON bp.tenant_id = c.tenant_id AND bp.car_id = c.id AND bp.brand_id = @brandId";

    private const string BrandPriceColumns =
        "bp.price_per_day AS brand_price_per_day, bp.price_per_week AS brand_price_per_week, (bp.car_id IS NOT NULL) AS has_brand_price";

    // The same columns in a query grouped by c.id: bp has at most one row per car.
    private const string GroupedBrandPriceColumns =
        "MAX(bp.price_per_day) AS brand_price_per_day, MAX(bp.price_per_week) AS brand_price_per_week, (MAX(bp.car_id) IS NOT NULL) AS has_brand_price";

    private const string EffectiveDayPrice = "COALESCE(bp.price_per_day, c.price_per_day)";

    public async Task<CarPage> ListAsync(string tenantId, string? brandId, CarListQuery query, CancellationToken cancellationToken)
    {
        var where = new StringBuilder("WHERE c.tenant_id = @TenantId AND c.is_available = true");
        var parameters = new DynamicParameters();
        parameters.Add("TenantId", tenantId);
        parameters.Add("brandId", brandId);

        if (query.Category is not null)
        {
            where.Append(" AND c.category = @Category");
            parameters.Add("Category", query.Category);
        }

        if (query.Fuel is not null)
        {
            where.Append(" AND c.fuel = @Fuel");
            parameters.Add("Fuel", query.Fuel);
        }

        if (query.Transmission is not null)
        {
            where.Append(" AND c.transmission = @Transmission");
            parameters.Add("Transmission", query.Transmission);
        }

        if (query.PriceMin is not null)
        {
            where.Append($" AND {EffectiveDayPrice} >= @PriceMin");
            parameters.Add("PriceMin", query.PriceMin);
        }

        if (query.PriceMax is not null)
        {
            where.Append($" AND {EffectiveDayPrice} <= @PriceMax");
            parameters.Add("PriceMax", query.PriceMax);
        }

        if (query.Search is not null)
        {
            where.Append(" AND CONCAT(c.brand, ' ', c.model) LIKE @Search");
            parameters.Add("Search", $"%{EscapeLike(query.Search)}%");
        }

        var orderBy = query.Sort switch
        {
            CarSort.PriceAsc => "COALESCE(MAX(bp.price_per_day), c.price_per_day) ASC",
            CarSort.PriceDesc => "COALESCE(MAX(bp.price_per_day), c.price_per_day) DESC",
            CarSort.Newest => "c.created_at DESC",
            _ => "c.sort_order ASC, c.created_at DESC",
        };

        parameters.Add("Limit", query.Limit);
        parameters.Add("Offset", query.Offset);

        var sql = $"""
            SELECT c.*, {PrimaryImage} AS image,
                   COALESCE(AVG(rv.rating), 0) AS avg_rating,
                   COUNT(rv.id) AS review_count,
                   {GroupedBrandPriceColumns}
            FROM cars c
            {BrandPriceJoin}
            {RatingJoins}
            {where}
            GROUP BY c.id
            ORDER BY {orderBy}
            LIMIT @Limit OFFSET @Offset;

            SELECT COUNT(*) FROM cars c {BrandPriceJoin} {where};
            """;

        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var results = await connection.QueryMultipleAsync(
            new CommandDefinition(sql, parameters, cancellationToken: cancellationToken));

        var cars = (await results.ReadAsync<CarSummary>()).Select(car => car.WithBrandPrice()).ToList();
        var total = await results.ReadSingleAsync<int>();
        return new CarPage(cars, total);
    }

    public async Task<IReadOnlyList<CarSummary>> ListFeaturedAsync(string tenantId, string? brandId, CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT c.*, {PrimaryImage} AS image, {BrandPriceColumns}
            FROM cars c
            {BrandPriceJoin}
            WHERE c.tenant_id = @tenantId AND c.is_available = true AND c.is_featured = true
            ORDER BY c.sort_order ASC
            LIMIT 6
            """;

        await using var connection = await connections.OpenAsync(cancellationToken);
        var cars = await connection.QueryAsync<CarSummary>(new CommandDefinition(sql, new { tenantId, brandId }, cancellationToken: cancellationToken));
        return cars.Select(car => car.WithBrandPrice()).ToList();
    }

    public async Task<Car?> GetBySlugAsync(string tenantId, string? brandId, string slug, CancellationToken cancellationToken)
    {
        var carSql = $"""
            SELECT c.*,
                   COALESCE(AVG(rv.rating), 0) AS avg_rating,
                   COUNT(rv.id) AS review_count,
                   {GroupedBrandPriceColumns}
            FROM cars c
            {BrandPriceJoin}
            {RatingJoins}
            WHERE c.tenant_id = @tenantId AND c.slug = @slug
            GROUP BY c.id
            """;

        await using var connection = await connections.OpenAsync(cancellationToken);
        var car = await connection.QuerySingleOrDefaultAsync<Car>(
            new CommandDefinition(carSql, new { tenantId, brandId, slug }, cancellationToken: cancellationToken));
        if (car is null)
        {
            return null;
        }

        const string detailsSql = """
            SELECT id, url, alt_text, is_primary, sort_order
            FROM car_images WHERE tenant_id = @tenantId AND car_id = @id ORDER BY sort_order;

            SELECT rv.id, rv.customer_account_id AS user_id, rv.reservation_id, rv.rating, rv.comment, rv.is_approved,
                   rv.admin_reply, rv.replied_at, rv.created_at, u.first_name, u.last_name
            FROM reviews rv JOIN customer_accounts u ON u.tenant_id = rv.tenant_id AND u.id = rv.customer_account_id
            WHERE rv.tenant_id = @tenantId
              AND rv.reservation_id IN (SELECT id FROM reservations WHERE tenant_id = @tenantId AND car_id = @id)
              AND rv.is_approved = true
            ORDER BY rv.created_at DESC LIMIT 10;
            """;

        await using var details = await connection.QueryMultipleAsync(
            new CommandDefinition(detailsSql, new { tenantId, id = car.Id }, cancellationToken: cancellationToken));
        var images = (await details.ReadAsync<CarImage>()).AsList();
        var reviews = (await details.ReadAsync<CarReview>()).AsList();

        return car.WithBrandPrice() with { Images = images, Reviews = reviews };
    }

    public async Task<bool?> IsAvailableAsync(string tenantId, string carId, BookingPeriod period, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT is_available FROM cars WHERE tenant_id = @tenantId AND id = @carId;

            SELECT EXISTS (
                SELECT 1 FROM reservations
                WHERE tenant_id = @tenantId AND car_id = @carId
                  AND status IN @statuses
                  AND pickup_date < @dropoff AND dropoff_date > @pickup
            );
            """;

        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var results = await connection.QueryMultipleAsync(new CommandDefinition(
            sql,
            new { tenantId, carId, statuses = OccupyingStatuses, pickup = period.Pickup, dropoff = period.Dropoff },
            cancellationToken: cancellationToken));

        var isAvailable = await results.ReadSingleOrDefaultAsync<bool?>();
        if (isAvailable is null)
        {
            return null;
        }

        var hasOverlap = await results.ReadSingleAsync<bool>();
        return isAvailable.Value && !hasOverlap;
    }

    public async Task<IReadOnlyList<BlockedPeriod>> ListBlockedPeriodsAsync(string tenantId, string carId, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT pickup_date, dropoff_date FROM reservations
            WHERE tenant_id = @tenantId AND car_id = @carId AND status IN @statuses
            ORDER BY pickup_date
            """;

        await using var connection = await connections.OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<BlockedPeriod>(new CommandDefinition(
            sql,
            new { tenantId, carId, statuses = OccupyingStatuses },
            cancellationToken: cancellationToken));
        return rows.AsList();
    }

    /// <summary>Treats % and _ in the search text as literal characters.</summary>
    private static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);
}
