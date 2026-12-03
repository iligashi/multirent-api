namespace NexoraRent.Infrastructure.Data;

/// <summary>SQL shared by the repositories that return whole <c>reservations</c> rows.</summary>
internal static class ReservationSql
{
    /// <summary>
    /// Every column of <c>reservations r</c>, in table order (<c>r.*</c> in Express). <c>user_id</c>
    /// is the customer account (docs/adr/0004-staff-identity-and-customer-accounts.md): the API
    /// field keeps its name.
    /// </summary>
    public const string Columns = """
        r.id, r.reservation_no, r.customer_account_id AS user_id, r.car_id, r.pickup_location, r.dropoff_location,
        r.pickup_date, r.dropoff_date, r.status, r.hold_expires_at, r.total_days, r.daily_rate, r.extras_total,
        r.discount, r.total_price, r.guest_name, r.guest_email, r.guest_phone, r.notes,
        r.admin_notes, r.created_at, r.updated_at, r.loyalty_points_earned, r.loyalty_points_redeemed
        """;
}
