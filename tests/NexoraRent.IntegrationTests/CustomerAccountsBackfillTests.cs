using Dapper;
using NexoraRent.Infrastructure.Migrations;

namespace NexoraRent.IntegrationTests;

/// <summary>
/// Customer accounts backfill (docs/adr/0004-staff-identity-and-customer-accounts.md, migration
/// of current data) on the seeded database. Runs with the tenancy backfill tests, after the others.
/// </summary>
[Collection(TenancyBackfillRuns.Name)]
public class CustomerAccountsBackfillTests(ApiFixture api)
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_customer_has_an_account_with_the_same_id_email_and_password()
    {
        await using var db = await api.OpenDatabaseAsync();
        await TenancyBackfill.RunAsync(db, Cancel);

        var account = await db.QuerySingleAsync<(string Email, string PasswordHash, string TenantId)>(
            "SELECT email, password_hash, tenant_id FROM customer_accounts WHERE id = @id", new { id = TestData.CustomerId });
        var user = await db.QuerySingleAsync<(string Email, string PasswordHash)>(
            "SELECT email, password_hash FROM users WHERE id = @id", new { id = TestData.CustomerId });

        Assert.Equal(user, (account.Email, account.PasswordHash));
        Assert.Equal(await db.ExecuteScalarAsync<string>("SELECT id FROM tenants ORDER BY created_at, id LIMIT 1"), account.TenantId);
        Assert.Equal(0, await db.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM reservations WHERE user_id = @id AND NOT (customer_account_id <=> user_id)", new { id = TestData.CustomerId }));
    }

    [Fact]
    public async Task A_staff_user_with_customer_history_gets_an_account_of_its_own_and_the_history_moves_to_it()
    {
        await using var db = await api.OpenDatabaseAsync();
        await TenancyBackfill.RunAsync(db, Cancel);

        // The seeded owner has a loyalty account; staff identities never book.
        var account = await db.QuerySingleAsync<(string Id, string Email)>("""
            SELECT c.id, c.email FROM customer_accounts c JOIN users u ON u.email = c.email WHERE u.id = @owner
            """, new { owner = TestData.OwnerId });
        Assert.NotEqual(TestData.OwnerId, account.Id);
        Assert.Equal(
            await db.ExecuteScalarAsync<DateTime>("SELECT created_at FROM users WHERE id = @owner", new { owner = TestData.OwnerId }),
            await db.ExecuteScalarAsync<DateTime>("SELECT created_at FROM customer_accounts WHERE id = @id", new { id = account.Id }));
        Assert.Equal(account.Id, await db.ExecuteScalarAsync<string>(
            "SELECT customer_account_id FROM loyalty_accounts WHERE user_id = @owner", new { owner = TestData.OwnerId }));

        // Staff without customer history get none.
        Assert.Equal(0, await db.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM customer_accounts c JOIN users u ON u.email = c.email WHERE u.id = @staff", new { staff = TestData.StaffId }));
    }

    [Fact]
    public async Task A_late_sign_up_is_copied_once_and_the_account_is_not_overwritten_afterwards()
    {
        await using var db = await api.OpenDatabaseAsync();
        var id = Guid.NewGuid().ToString();
        await db.ExecuteAsync(
            "INSERT INTO users (id, email, password_hash, first_name, last_name, role) VALUES (@id, @email, 'hash-1', 'New', 'Customer', 'customer')",
            new { id, email = $"customer-{id[..8]}@example.test" });
        try
        {
            // A sign-up without bookings, made after the last run, is reported until the next one.
            Assert.True((await CustomerAccountsBackfill.CountUnlinkedAsync(db, Cancel))["users"] >= 1);

            Assert.True((await TenancyBackfill.RunAsync(db, Cancel)).CustomerRowsSynced >= 1);

            // Since the cutover the account is the customer's record: users is never copied over it again.
            await db.ExecuteAsync("UPDATE users SET password_hash = 'hash-2', phone = '+38349000000' WHERE id = @id", new { id });
            Assert.Equal(0, (await TenancyBackfill.RunAsync(db, Cancel)).CustomerRowsSynced);
            Assert.Equal(("hash-1", (string?)null), await db.QuerySingleAsync<(string, string?)>(
                "SELECT password_hash, phone FROM customer_accounts WHERE id = @id", new { id }));
            Assert.Empty(await CustomerAccountsBackfill.CountUnlinkedAsync(db, Cancel));
        }
        finally
        {
            await db.ExecuteAsync("DELETE FROM customer_accounts WHERE id = @id; DELETE FROM users WHERE id = @id;", new { id });
        }
    }
}
