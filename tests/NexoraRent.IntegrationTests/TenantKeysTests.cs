using Dapper;
using MySqlConnector;

namespace NexoraRent.IntegrationTests;

/// <summary>
/// What the database itself enforces after the enforce step (docs/adr/0007-tenant-aware-keys.md,
/// 008_tenancy_enforce.sql): business keys are unique per tenant, and a row cannot reference a
/// row of another tenant even if the code forgot to check. Each test adds a second tenant and
/// removes it again.
/// </summary>
public class TenantKeysTests(ApiFixture api)
{
    private const string GolfSlug = "volkswagen-golf-8";
    private const string GolfPlate = "01-111-AA";

    [Fact]
    public async Task Another_tenant_may_reuse_a_car_slug_and_plate_and_a_settings_key_but_the_same_tenant_may_not()
    {
        await using var db = await api.OpenDatabaseAsync();
        var other = await CreateTenantAsync(db);
        try
        {
            await db.ExecuteAsync("""
                INSERT INTO cars (id, tenant_id, brand, model, year, slug, category, fuel, transmission, license_plate, price_per_day)
                VALUES (UUID(), @other, 'Volkswagen', 'Golf 8', 2023, @slug, 'compact', 'diesel', 'manual', @plate, 30.00);
                INSERT INTO settings (tenant_id, `key`, `value`) VALUES (@other, 'currency', '"EUR"');
                """, new { other, slug = GolfSlug, plate = GolfPlate });

            var duplicate = await Assert.ThrowsAsync<MySqlException>(() => db.ExecuteAsync("""
                INSERT INTO cars (id, tenant_id, brand, model, year, slug, category, fuel, transmission, price_per_day)
                VALUES (UUID(), @other, 'Volkswagen', 'Golf 8', 2023, @slug, 'compact', 'diesel', 'manual', 30.00)
                """, new { other, slug = GolfSlug }));
            Assert.Equal(MySqlErrorCode.DuplicateKeyEntry, duplicate.ErrorCode);
        }
        finally
        {
            await DeleteTenantAsync(db, other);
        }
    }

    [Fact]
    public async Task A_row_cannot_reference_a_row_of_another_tenant()
    {
        await using var db = await api.OpenDatabaseAsync();
        var other = await CreateTenantAsync(db);
        try
        {
            var image = await Assert.ThrowsAsync<MySqlException>(() => db.ExecuteAsync(
                "INSERT INTO car_images (id, tenant_id, car_id, url) VALUES (UUID(), @other, @car, 'https://img.example.test/x.jpg')",
                new { other, car = TestData.GolfId }));
            Assert.Equal(MySqlErrorCode.NoReferencedRow2, image.ErrorCode);

            var booking = await Assert.ThrowsAsync<MySqlException>(() => db.ExecuteAsync("""
                INSERT INTO reservations (id, tenant_id, reservation_no, car_id, pickup_date, dropoff_date, status, total_days, daily_rate, total_price)
                VALUES (UUID(), @other, 'KEYS-1', @car, '2031-05-01 10:00:00', '2031-05-02 10:00:00', 'pending', 1, 35.00, 35.00)
                """, new { other, car = TestData.GolfId }));
            Assert.Equal(MySqlErrorCode.NoReferencedRow2, booking.ErrorCode);
        }
        finally
        {
            await DeleteTenantAsync(db, other);
        }
    }

    [Fact]
    public async Task The_booking_overlap_check_can_use_the_tenant_leading_index()
    {
        await using var db = await api.OpenDatabaseAsync();

        var tenant = await db.ExecuteScalarAsync<string>("SELECT id FROM tenants ORDER BY created_at, id LIMIT 1");
        var plan = await db.QuerySingleAsync("""
            EXPLAIN SELECT id FROM reservations
            WHERE tenant_id = @tenant AND car_id = @car
              AND status IN ('pending', 'confirmed', 'active')
              AND pickup_date < '2031-01-03 10:00:00' AND dropoff_date > '2031-01-01 10:00:00'
            """, new { tenant, car = TestData.GolfId });

        Assert.Contains("idx_res_tenant_car_status_dates", (string)((IDictionary<string, object>)plan)["possible_keys"]);
    }

    private static async Task<string> CreateTenantAsync(MySqlConnection db)
    {
        var id = Guid.NewGuid().ToString();
        // Created "later" than the initial tenant, so it is never taken for the first tenant.
        await db.ExecuteAsync(
            "INSERT INTO tenants (id, slug, name, status, created_at) VALUES (@id, @slug, 'Keys', 'trial', CURRENT_TIMESTAMP + INTERVAL 1 DAY)",
            new { id, slug = $"keys-{id[..8]}" });
        return id;
    }

    private static async Task DeleteTenantAsync(MySqlConnection db, string id) =>
        await db.ExecuteAsync("""
            DELETE FROM settings WHERE tenant_id = @id;
            DELETE FROM cars WHERE tenant_id = @id;
            DELETE FROM tenants WHERE id = @id;
            """, new { id });
}
