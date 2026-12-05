using System.Text;
using Dapper;
using MySqlConnector;

namespace NexoraRent.IntegrationTests;

/// <summary>
/// A company of its own for the cross-tenant matrix: a row in every tenant-owned table, a verified
/// store domain, an owner (a staff user with the owner role) and a customer. Every text it can
/// carry holds <see cref="Marker"/>, so a response that shows any of it to another tenant is caught.
/// Its bookings, revenue, expenses and maintenance fall in the current windows of the dashboards,
/// so a total that counted it for another tenant would change.
/// Created "later" than the initial tenant, so it is never taken for the first tenant; disposing
/// it deletes every row of the tenant, including those its own requests made.
/// </summary>
internal sealed class TenantWorld : IAsyncDisposable
{
    /// <summary>The password of every world customer (the bcrypt hash below).</summary>
    public const string Password = "correct horse battery staple";

    private const string PasswordHash = "$2a$12$PSPRUFzAiMBKknv4s/E7oO6mniEytDIPCmM/hxiNHQt0sdvCdANLC";

    private readonly MySqlConnection db;

    private TenantWorld(MySqlConnection db, TenantIds ids)
    {
        this.db = db;
        Ids = ids;
    }

    public TenantIds Ids { get; }

    public static async Task<TenantWorld> CreateAsync(ApiFixture api)
    {
        var db = await api.OpenDatabaseAsync();
        string New() => Guid.NewGuid().ToString();
        var tag = Guid.NewGuid().ToString("N")[..10];
        var ids = new TenantIds
        {
            Tenant = New(),
            Marker = $"Mx{tag}",
            Host = $"matrix-{tag}.example.test",
            Brand = New(),
            Owner = New(),
            Membership = New(),
            Invitation = New(),
            Customer = New(),
            CustomerEmail = $"matrix-{tag}@example.test",
            Car = New(),
            CarSlug = $"matrix-{tag}",
            Image = New(),
            Location = New(),
            Extra = New(),
            Reservation = New(),
            Driver = New(),
            Scan = New(),
            CompletedReservation = New(),
            Review = New(),
            Blog = New(),
            BlogSlug = $"matrix-{tag}",
            Message = New(),
            Expense = New(),
            MaintenanceType = New(),
            MaintenanceRecord = New(),
            LoyaltyAccount = New(),
            Reward = New(),
            Template = New(),
            Rule = New(),
            Delivery = New(),
            BillingInvoice = New(),
        };

        await db.ExecuteAsync("""
            INSERT INTO tenants (id, slug, name, status, created_at)
              VALUES (@Tenant, @Slug, @Marker, 'active', CURRENT_TIMESTAMP + INTERVAL 1 DAY);
            INSERT INTO legal_entities (id, tenant_id, legal_name) VALUES (@LegalEntity, @Tenant, @Marker);
            INSERT INTO brands (id, tenant_id, legal_entity_id, slug, name) VALUES (@Brand, @Tenant, @LegalEntity, @Slug, @Marker);
            INSERT INTO tenant_domains (id, tenant_id, brand_id, host, kind, verified_at)
              VALUES (@Domain, @Tenant, @Brand, @Host, 'custom', CURRENT_TIMESTAMP);

            INSERT INTO users (id, email, password_hash, first_name, last_name) VALUES (@Owner, @OwnerEmail, 'x', @Marker, 'Owner');
            INSERT INTO tenant_memberships (id, tenant_id, user_id, status) VALUES (@Membership, @Tenant, @Owner, 'active');
            INSERT INTO membership_role_assignments (tenant_id, membership_id, role_key) VALUES (@Tenant, @Membership, 'tenant_owner');
            INSERT INTO tenant_invitations (id, tenant_id, email, role_key, token_hash, invited_by, expires_at)
              VALUES (@Invitation, @Tenant, @InvitationEmail, 'reservation_agent', @InvitationHash, @Owner, UTC_TIMESTAMP() + INTERVAL 7 DAY);
            INSERT INTO customer_accounts (id, tenant_id, email, password_hash, first_name, last_name, phone)
              VALUES (@Customer, @Tenant, @CustomerEmail, @PasswordHash, @Marker, 'Customer', '+38344999000');

            INSERT INTO cars (id, tenant_id, brand, model, year, slug, category, fuel, transmission, license_plate, price_per_day, description, is_available, is_featured)
              VALUES (@Car, @Tenant, 'Matrix', @Marker, 2024, @CarSlug, 'economy', 'petrol', 'manual', @Slug, 30.00, @Marker, true, true);
            INSERT INTO car_images (id, tenant_id, car_id, url, alt_text, is_primary) VALUES (@Image, @Tenant, @Car, '/uploads/matrix.webp', @Marker, true);
            INSERT INTO branches (id, tenant_id, name, city, is_active) VALUES (@Location, @Tenant, @Marker, 'Drenas', true);
            UPDATE cars SET home_branch_id = @Location WHERE tenant_id = @Tenant AND id = @Car;
            INSERT INTO brand_branches (tenant_id, brand_id, branch_id) VALUES (@Tenant, @Brand, @Location);
            INSERT INTO invitation_branch_scopes (tenant_id, invitation_id, branch_id) VALUES (@Tenant, @Invitation, @Location);
            INSERT INTO extras (id, tenant_id, name, price_per_day, is_active) VALUES (@Extra, @Tenant, @Marker, 4.00, true);
            INSERT INTO seasonal_pricing (id, tenant_id, car_id, name, start_date, end_date, multiplier)
              VALUES (@Season, @Tenant, @Car, @Marker, '2032-07-01', '2032-07-31', 1.10);
            INSERT INTO pricing_rules (id, tenant_id, name, type, car_id, multiplier, conditions) VALUES (@Rule, @Tenant, @Marker, 'demand', @Car, 1.10, '{}');

            INSERT INTO reservations (id, tenant_id, reservation_no, customer_account_id, car_id, pickup_location, dropoff_location,
                pickup_date, dropoff_date, status, total_days, daily_rate, total_price, notes)
              VALUES (@Reservation, @Tenant, @ReservationNo, @Customer, @Car, @Location, @Location,
                CURRENT_DATE + INTERVAL 1 DAY + INTERVAL 10 HOUR, CURRENT_DATE + INTERVAL 3 DAY + INTERVAL 10 HOUR, 'confirmed', 2, 30.00, 60.00, @Marker),
                (@CompletedReservation, @Tenant, @CompletedNo, @Customer, @Car, @Location, @Location,
                CURRENT_DATE - INTERVAL 5 DAY + INTERVAL 10 HOUR, CURRENT_DATE - INTERVAL 3 DAY + INTERVAL 10 HOUR, 'completed', 2, 30.00, 60.00, @Marker);
            INSERT INTO rental_drivers (id, tenant_id, reservation_id, is_primary, full_name, date_of_birth, licence_number, licence_country,
                licence_categories, licence_issued_on, licence_expires_on, id_document_type, id_document_number, id_document_expires_on,
                check_result, check_failures, checked_at)
              VALUES (@Driver, @Tenant, @CompletedReservation, FALSE, @Marker, '1990-04-02', @Slug, 'XK',
                'B', '2010-05-01', '2040-05-01', 'passport', @Slug, '2040-05-01', 'passed', JSON_ARRAY(), UTC_TIMESTAMP());
            INSERT INTO driver_document_scans (id, tenant_id, reservation_id, driver_id, kind, object_key, byte_size, sha256)
              VALUES (@Scan, @Tenant, @CompletedReservation, @Driver, 'passport', CONCAT('tenants/', @Tenant, '/scans/', @Scan), 1, REPEAT('0', 64));
            INSERT INTO reservation_extras (id, tenant_id, reservation_id, extra_id, quantity, price) VALUES (@ReservationExtra, @Tenant, @Reservation, @Extra, 1, 8.00);
            INSERT INTO reviews (id, tenant_id, customer_account_id, reservation_id, rating, comment, is_approved)
              VALUES (@Review, @Tenant, @Customer, @CompletedReservation, 5, @Marker, true);

            INSERT INTO blog_posts (id, tenant_id, title, slug, content, is_published, published_at)
              VALUES (@Blog, @Tenant, @Marker, @BlogSlug, @Marker, true, '2026-01-01 08:00:00');
            INSERT INTO contact_messages (id, tenant_id, name, email, message) VALUES (@Message, @Tenant, @Marker, @CustomerEmail, @Marker);
            INSERT INTO settings (tenant_id, `key`, value) VALUES (@Tenant, 'company_name', @MarkerJson);

            INSERT INTO car_expenses (id, tenant_id, car_id, category, description, amount, expense_date)
              VALUES (@Expense, @Tenant, @Car, 'fuel', @Marker, 5.00, CURRENT_DATE);
            INSERT INTO maintenance_types (id, tenant_id, name) VALUES (@MaintenanceType, @Tenant, @Marker);
            INSERT INTO maintenance_records (id, tenant_id, car_id, maintenance_type_id, scheduled_date, next_due_date, notes)
              VALUES (@MaintenanceRecord, @Tenant, @Car, @MaintenanceType, CURRENT_DATE + INTERVAL 3 DAY, CURRENT_DATE + INTERVAL 10 DAY, @Marker);

            INSERT INTO loyalty_accounts (id, tenant_id, customer_account_id, points_balance, lifetime_points)
              VALUES (@LoyaltyAccount, @Tenant, @Customer, 100, 100);
            INSERT INTO loyalty_transactions (id, tenant_id, account_id, reservation_id, type, points, description)
              VALUES (@LoyaltyTransaction, @Tenant, @LoyaltyAccount, @CompletedReservation, 'earn', 100, @Marker);
            INSERT INTO loyalty_rewards (id, tenant_id, name, type, value, points_cost) VALUES (@Reward, @Tenant, @Marker, 'discount_fixed', 5, 50);

            INSERT INTO notification_templates (id, tenant_id, type, channel, template_name, template_body)
              VALUES (@Template, @Tenant, 'booking_confirmation', 'whatsapp', @Marker, @Marker);
            INSERT INTO notification_log (id, tenant_id, reservation_id, customer_account_id, type, channel, recipient, status)
              VALUES (@Notification, @Tenant, @Reservation, @Customer, 'booking_confirmation', 'whatsapp', @Marker, 'sent');

            INSERT INTO delivery_assignments (id, tenant_id, reservation_id, driver_id, type, destination_address)
              VALUES (@Delivery, @Tenant, @Reservation, @Owner, 'delivery', @Marker);
            INSERT INTO driver_locations (id, tenant_id, driver_id, assignment_id, lat, lng) VALUES (@DriverLocation, @Tenant, @Owner, @Delivery, 42, 21);

            INSERT INTO billing_invoices (id, tenant_id, period_start, period_end, branch_count, base_price_cents, branch_price_cents,
                total_cents, currency, status, provider, failure_reason)
              VALUES (@BillingInvoice, @Tenant, CURRENT_DATE, CURRENT_DATE + INTERVAL 1 MONTH, 1, 4900, 1900, 6800, 'EUR', 'failed', 'demo', @Marker);
            """,
            new
            {
                ids.Tenant, ids.Marker, ids.Host, ids.Owner, ids.Membership, ids.Invitation, ids.Customer, ids.CustomerEmail, ids.Car, ids.CarSlug, ids.Image,
                ids.Location, ids.Extra, ids.Reservation, ids.CompletedReservation, ids.Driver, ids.Scan, ids.Review, ids.Blog, ids.BlogSlug, ids.Message,
                ids.Expense, ids.MaintenanceType, ids.MaintenanceRecord, ids.LoyaltyAccount, ids.Reward, ids.Template, ids.Rule, ids.Delivery,
                ids.BillingInvoice,
                Slug = $"matrix-{tag}",
                MarkerJson = $"\"{ids.Marker}\"",
                OwnerEmail = $"matrix-owner-{tag}@example.test",
                PasswordHash,
                ReservationNo = $"MX-{tag[..8]}",
                CompletedNo = $"MY-{tag[..8]}",
                LegalEntity = New(),
                ids.Brand,
                Domain = New(),
                InvitationEmail = $"{ids.Marker}@example.test",
                InvitationHash = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
                Season = New(),
                ReservationExtra = New(),
                LoyaltyTransaction = New(),
                Notification = New(),
                DriverLocation = New(),
            });
        return new TenantWorld(db, ids);
    }

    /// <summary>Every id of the tenant's rows and its members, as it is now: what no other tenant may see.</summary>
    public async Task<IReadOnlySet<string>> IdsAsync()
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var table in await TablesAsync(withCharId: true))
        {
            found.UnionWith(await db.QueryAsync<string>($"SELECT id FROM `{table}` WHERE tenant_id = @Tenant", new { Ids.Tenant }));
        }

        found.UnionWith(await db.QueryAsync<string>("SELECT user_id FROM tenant_memberships WHERE tenant_id = @Tenant", new { Ids.Tenant }));
        return found;
    }

    /// <summary>All of the tenant's rows, its own row and its owner's, as text: equal snapshots mean nothing changed.</summary>
    public async Task<string> SnapshotAsync()
    {
        var text = new StringBuilder();
        foreach (var table in await TablesAsync(withCharId: false))
        {
            var rows = (await db.QueryAsync($"SELECT * FROM `{table}` WHERE tenant_id = @Tenant", new { Ids.Tenant }))
                .Select(row => string.Join("|", ((IDictionary<string, object?>)row).OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => $"{c.Key}={c.Value}")))
                .Order(StringComparer.Ordinal);
            text.Append(table).Append(':').AppendJoin('\n', rows).Append('\n');
        }

        foreach (var sql in new[] { "SELECT * FROM tenants WHERE id = @Tenant", "SELECT * FROM users WHERE id = @Owner" })
        {
            foreach (var row in await db.QueryAsync(sql, new { Ids.Tenant, Ids.Owner }))
            {
                text.AppendJoin('|', ((IDictionary<string, object?>)row).Values).Append('\n');
            }
        }

        return text.ToString();
    }

    public async ValueTask DisposeAsync()
    {
        var deletes = string.Concat((await TablesAsync(withCharId: false)).Select(table => $"DELETE FROM `{table}` WHERE tenant_id = @Tenant;"));
        await db.ExecuteAsync(
            $"SET FOREIGN_KEY_CHECKS = 0; {deletes} DELETE FROM users WHERE id = @Owner; DELETE FROM tenants WHERE id = @Tenant; SET FOREIGN_KEY_CHECKS = 1;",
            new { Ids.Tenant, Ids.Owner });
        await db.DisposeAsync();
    }

    /// <summary>The tables with a <c>tenant_id</c>, read from the schema so a new one is never missed.</summary>
    private async Task<IReadOnlyList<string>> TablesAsync(bool withCharId) =>
        (await db.QueryAsync<string>("""
            SELECT c.table_name FROM information_schema.columns c
            JOIN information_schema.tables t ON t.table_schema = c.table_schema AND t.table_name = c.table_name AND t.table_type = 'BASE TABLE'
            WHERE c.table_schema = DATABASE() AND c.column_name = 'tenant_id'
              AND (@withCharId = 0 OR EXISTS (
                SELECT 1 FROM information_schema.columns i
                WHERE i.table_schema = c.table_schema AND i.table_name = c.table_name AND i.column_name = 'id' AND i.data_type = 'char'))
            ORDER BY c.table_name
            """, new { withCharId })).ToList();
}

/// <summary>The ids of one tenant's rows that the matrix aims at; empty where the tenant has none.</summary>
internal sealed record TenantIds
{
    public string Tenant { get; init; } = "";
    public string Marker { get; init; } = "";

    /// <summary>The verified store domain; null for the initial tenant's store, reached without a host.</summary>
    public string? Host { get; init; }

    /// <summary>The storefront brand of <see cref="Host"/>.</summary>
    public string Brand { get; init; } = "";

    public string Owner { get; init; } = "";

    /// <summary>The owner's membership.</summary>
    public string Membership { get; init; } = "";

    /// <summary>An open staff invitation (ADR 17).</summary>
    public string Invitation { get; init; } = "";
    public string Customer { get; init; } = "";
    public string CustomerEmail { get; init; } = "";
    public string Car { get; init; } = "";
    public string CarSlug { get; init; } = "";
    public string Image { get; init; } = "";
    public string Location { get; init; } = "";
    public string Extra { get; init; } = "";
    public string Reservation { get; init; } = "";

    /// <summary>An additional driver of <see cref="CompletedReservation"/>, with documents.</summary>
    public string Driver { get; init; } = "";

    /// <summary>A scan of <see cref="Driver"/>'s documents; its row only, no stored file.</summary>
    public string Scan { get; init; } = "";
    public string CompletedReservation { get; init; } = "";
    public string Review { get; init; } = "";
    public string Blog { get; init; } = "";
    public string BlogSlug { get; init; } = "";
    public string Message { get; init; } = "";
    public string Expense { get; init; } = "";
    public string MaintenanceType { get; init; } = "";
    public string MaintenanceRecord { get; init; } = "";
    public string LoyaltyAccount { get; init; } = "";
    public string Reward { get; init; } = "";
    public string Template { get; init; } = "";
    public string Rule { get; init; } = "";
    public string Delivery { get; init; } = "";

    /// <summary>A failed MultiRent subscription charge (ADR 21), for its PDF (ADR 22).</summary>
    public string BillingInvoice { get; init; } = "";
}
