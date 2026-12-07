using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using MySqlConnector;
using NexoraRent.Api.Auth;
using NexoraRent.Core.Billing;
using NexoraRent.Core.Documents;
using NexoraRent.Core.Platform;
using NexoraRent.Core.Tenancy;

namespace NexoraRent.IntegrationTests;

/// <summary>
/// Subscription billing (ADR 21) with the demo provider: the owner's card, renewals, a declined
/// card, grace and paused bookings, cancelling, and the platform's complimentary switch.
/// </summary>
public class BillingApiTests(ApiFixture api)
{
    private const string Billing = "/api/v1/admin/billing";

    private static readonly BillingMail Mail = new("https://app.example.test");

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_trial_is_charged_renewed_declined_paused_and_paid_again()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        await using var db = await api.OpenDatabaseAsync();
        var now = DateTime.UtcNow;
        await ClearInvoicesAsync(db, world.Ids.Tenant);
        await StartTrialAsync(db, world.Ids.Tenant, now.AddDays(10));
        var owner = TestData.AccessToken(world.Ids.Owner);
        var recent = TestData.RecentToken(world.Ids.Owner);

        // The trial: one active branch, so €49 + €19.
        var overview = await SendAsync(HttpMethod.Get, Billing, owner);
        Assert.Equal(HttpStatusCode.OK, overview.Status);
        Assert.Equal("trialing", overview.Body.GetProperty("subscription").GetProperty("status").GetString());
        Assert.Equal(1, overview.Body.GetProperty("active_branches").GetInt32());
        Assert.Equal(6800, overview.Body.GetProperty("next_charge_cents").GetInt32());
        Assert.False(overview.Body.GetProperty("live").GetBoolean());
        Assert.Equal(["approve", "decline"], overview.Body.GetProperty("test_cards").EnumerateArray().Select(card => card.GetString()));

        // Saving a card needs a recent sign-in and a known test card; it charges nothing during the trial.
        var stale = await SendAsync(HttpMethod.Put, $"{Billing}/card", owner, new { test_card = DemoCards.Approve });
        Assert.Equal(HttpStatusCode.Forbidden, stale.Status);
        Assert.Equal("recent_sign_in_required", stale.Body.GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Put, $"{Billing}/card", recent, new { test_card = "4242424242424242" })).Status);
        var saved = await SendAsync(HttpMethod.Put, $"{Billing}/card", recent, new { test_card = DemoCards.Approve });
        Assert.Equal(HttpStatusCode.OK, saved.Status);
        Assert.Contains("4242", saved.Body.GetProperty("subscription").GetProperty("card_label").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain("card_token", saved.Body.GetProperty("subscription").GetRawText(), StringComparison.Ordinal);
        Assert.Equal(0, await InvoicesAsync(db, world.Ids.Tenant));

        // The trial ends: the card pays for the month that starts where the trial stopped.
        var trialEnd = await db.ExecuteScalarAsync<DateTime>("SELECT trial_ends_at FROM tenant_subscriptions WHERE tenant_id = @Tenant", new { world.Ids.Tenant });
        Assert.Equal(CycleStep.Charge, await CycleAsync(world.Ids.Tenant, trialEnd.AddMinutes(1)));
        var paid = await db.QuerySingleAsync<(string Status, DateTime Start, DateTime End)>(
            "SELECT status, current_period_start, current_period_end FROM tenant_subscriptions WHERE tenant_id = @Tenant", new { world.Ids.Tenant });
        Assert.Equal(("active", trialEnd, trialEnd.AddMonths(1)), paid);
        Assert.Equal(("paid", 6800, 1), await db.QuerySingleAsync<(string, int, int)>(
            "SELECT status, total_cents, branch_count FROM billing_invoices WHERE tenant_id = @Tenant", new { world.Ids.Tenant }));
        Assert.Equal(CycleStep.None, await CycleAsync(world.Ids.Tenant, trialEnd.AddMinutes(2)));

        // A declined card at renewal: past due from the period's end, with a failed invoice; a warning only.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, $"{Billing}/card", recent, new { test_card = DemoCards.Decline })).Status);
        Assert.Equal(CycleStep.Charge, await CycleAsync(world.Ids.Tenant, paid.End.AddMinutes(1)));
        Assert.Equal(("past_due", paid.End), await db.QuerySingleAsync<(string, DateTime)>(
            "SELECT status, past_due_since FROM tenant_subscriptions WHERE tenant_id = @Tenant", new { world.Ids.Tenant }));
        Assert.Equal(1, await db.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM billing_invoices WHERE tenant_id = @Tenant AND status = 'failed'", new { world.Ids.Tenant }));

        // The owner is emailed once about the failed renewal (ADR 22), with the invoice, the pause date and a link.
        var email = await db.QuerySingleAsync<(string To, string Subject, string Body, string Status)>(
            "SELECT to_email, subject, body_text, status FROM email_outbox WHERE tenant_id = @Tenant AND kind = 'billing.charge_failed'",
            new { world.Ids.Tenant });
        Assert.Equal(await db.ExecuteScalarAsync<string>("SELECT email FROM users WHERE id = @Owner", new { world.Ids.Owner }), email.To);
        Assert.Equal("queued", email.Status);
        Assert.Contains("payment failed", email.Subject, StringComparison.Ordinal);
        Assert.Contains("https://app.example.test/admin/billing", email.Body, StringComparison.Ordinal);
        Assert.Contains(BillingInvoicePdf.Date(paid.End.AddDays(14)), email.Body, StringComparison.Ordinal);
        Assert.Contains("Demo billing", email.Body, StringComparison.Ordinal);

        // The failed invoice as a PDF, kept out of caches; owners only, and only the company's own.
        var failedId = await db.ExecuteScalarAsync<string>(
            "SELECT id FROM billing_invoices WHERE tenant_id = @Tenant AND status = 'failed'", new { world.Ids.Tenant });
        using (var pdf = await GetAsync($"{Billing}/invoices/{failedId}/pdf", owner))
        {
            Assert.Equal(HttpStatusCode.OK, pdf.StatusCode);
            Assert.Equal("application/pdf", pdf.Content.Headers.ContentType?.MediaType);
            Assert.True(pdf.Headers.CacheControl?.NoStore);
            var text = System.Text.Encoding.Latin1.GetString(await pdf.Content.ReadAsByteArrayAsync(Cancel));
            Assert.StartsWith("%PDF", text, StringComparison.Ordinal);
            Assert.Contains("PAYMENT FAILED", text, StringComparison.Ordinal);
        }

        using (var missing = await GetAsync($"{Billing}/invoices/{Guid.NewGuid()}/pdf", owner))
        {
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }

        // Twenty days past due: the storefront stops taking bookings; every staff member sees why.
        await db.ExecuteAsync(
            "UPDATE tenant_subscriptions SET past_due_since = @since WHERE tenant_id = @Tenant", new { world.Ids.Tenant, since = now.AddDays(-20) });
        var standing = await SendAsync(HttpMethod.Get, $"{Billing}/standing", owner);
        Assert.Equal(BillingStandings.BookingsPaused, standing.Body.GetProperty("standing").GetString());
        var refused = await BookAsync(world.Ids);
        Assert.Equal(HttpStatusCode.Forbidden, refused.Status);
        Assert.Equal("bookings_paused", refused.Body.GetProperty("code").GetString());

        // A declined retry keeps it paused; a good card pays at once and opens the store again.
        var declined = await SendAsync(HttpMethod.Put, $"{Billing}/card", recent, new { test_card = DemoCards.Decline });
        Assert.Equal(HttpStatusCode.PaymentRequired, declined.Status);
        Assert.Equal("card_declined", declined.Body.GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, $"{Billing}/card", recent, new { test_card = DemoCards.Approve })).Status);
        Assert.Equal(BillingStandings.Ok, (await SendAsync(HttpMethod.Get, $"{Billing}/standing", owner)).Body.GetProperty("standing").GetString());
        Assert.Equal(HttpStatusCode.Created, (await BookAsync(world.Ids)).Status);
        Assert.Equal(4, await InvoicesAsync(db, world.Ids.Tenant));
    }

    [Fact]
    public async Task A_renewal_due_with_no_card_falls_past_due_and_tells_the_owners_once()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        await using var db = await api.OpenDatabaseAsync();
        var periodEnd = DateTime.UtcNow.AddDays(-1);
        periodEnd = periodEnd.AddTicks(-(periodEnd.Ticks % TimeSpan.TicksPerSecond));
        await ClearInvoicesAsync(db, world.Ids.Tenant);
        await db.ExecuteAsync("""
            INSERT INTO tenant_subscriptions (tenant_id, plan_id, status, current_period_start, current_period_end)
            SELECT @Tenant, id, 'active', @start, @periodEnd FROM billing_plans WHERE code = 'standard'
            """, new { world.Ids.Tenant, start = periodEnd.AddMonths(-1), periodEnd });

        Assert.Equal(CycleStep.MarkPastDue, await CycleAsync(world.Ids.Tenant, DateTime.UtcNow));
        Assert.Equal(CycleStep.None, await CycleAsync(world.Ids.Tenant, DateTime.UtcNow.AddMinutes(1)));
        var ownerEmail = await db.ExecuteScalarAsync<string>("SELECT email FROM users WHERE id = @Owner", new { world.Ids.Owner });
        Assert.Equal([ownerEmail!], await db.QueryAsync<string>(
            "SELECT to_email FROM email_outbox WHERE tenant_id = @Tenant AND kind = @kind", new { world.Ids.Tenant, kind = BillingEmailKinds.CardMissing }));
        Assert.Equal(0, await InvoicesAsync(db, world.Ids.Tenant));
    }

    [Fact]
    public async Task Cancelling_ends_the_subscription_at_the_periods_end_and_resuming_takes_it_back()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        await using var db = await api.OpenDatabaseAsync();
        var periodEnd = DateTime.UtcNow.AddDays(20);
        await ClearInvoicesAsync(db, world.Ids.Tenant);
        await db.ExecuteAsync("""
            INSERT INTO tenant_subscriptions (tenant_id, plan_id, status, current_period_start, current_period_end, provider, card_token, card_label)
            SELECT @Tenant, id, 'active', @start, @periodEnd, 'demo', 'demo_card_approve', 'Demo Visa' FROM billing_plans WHERE code = 'standard'
            """, new { world.Ids.Tenant, start = periodEnd.AddMonths(-1), periodEnd });
        var recent = TestData.RecentToken(world.Ids.Owner);

        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Post, $"{Billing}/cancel", TestData.AccessToken(world.Ids.Owner))).Status);
        var cancelled = await SendAsync(HttpMethod.Post, $"{Billing}/cancel", recent);
        Assert.Equal(HttpStatusCode.OK, cancelled.Status);
        Assert.True(cancelled.Body.GetProperty("subscription").GetProperty("cancel_at_period_end").GetBoolean());
        Assert.Equal(JsonValueKind.Null, cancelled.Body.GetProperty("next_charge_at").ValueKind);

        var resumed = await SendAsync(HttpMethod.Post, $"{Billing}/resume", recent);
        Assert.False(resumed.Body.GetProperty("subscription").GetProperty("cancel_at_period_end").GetBoolean());

        // Cancelled again and the period runs out: ended, nothing charged, bookings paused.
        await SendAsync(HttpMethod.Post, $"{Billing}/cancel", recent);
        Assert.Equal(CycleStep.Cancel, await CycleAsync(world.Ids.Tenant, periodEnd.AddMinutes(1)));
        Assert.Equal(0, await InvoicesAsync(db, world.Ids.Tenant));
        Assert.Equal(BillingStandings.BookingsPaused,
            (await SendAsync(HttpMethod.Get, $"{Billing}/standing", recent)).Body.GetProperty("standing").GetString());

        // Resuming a cancelled subscription charges the saved card.
        var back = await SendAsync(HttpMethod.Post, $"{Billing}/resume", recent);
        Assert.Equal(HttpStatusCode.OK, back.Status);
        Assert.Equal("active", back.Body.GetProperty("subscription").GetProperty("status").GetString());
        Assert.Equal(1, await InvoicesAsync(db, world.Ids.Tenant));
    }

    [Fact]
    public async Task Administrators_see_billing_without_the_card_only_owners_manage_it_and_a_trial_without_a_card_falls_past_due()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        await using var db = await api.OpenDatabaseAsync();
        // Whole seconds: a DATETIME column rounds fractions, which could leave a hair over 13 days of grace.
        var trialEnd = DateTime.UtcNow.AddDays(-1);
        trialEnd = trialEnd.AddTicks(-(trialEnd.Ticks % TimeSpan.TicksPerSecond));
        await ClearInvoicesAsync(db, world.Ids.Tenant);
        await StartTrialAsync(db, world.Ids.Tenant, trialEnd);
        var userId = Guid.NewGuid().ToString();
        await db.ExecuteAsync("""
            INSERT INTO users (id, email, password_hash, first_name, last_name) VALUES (@userId, @email, 'x', 'Test', 'Admin');
            INSERT INTO tenant_memberships (id, tenant_id, user_id, status) VALUES (@membershipId, @Tenant, @userId, 'active');
            INSERT INTO membership_role_assignments (tenant_id, membership_id, role_key) VALUES (@Tenant, @membershipId, @role);
            """, new { userId, membershipId = Guid.NewGuid().ToString(), email = $"admin-{userId[..8]}@example.test", role = TenantRoles.Administrator, world.Ids.Tenant });
        var managerId = Guid.NewGuid().ToString();
        await db.ExecuteAsync(
            "INSERT INTO users (id, email, password_hash, first_name, last_name) VALUES (@managerId, @email, 'x', 'Test', 'Manager');"
            + " INSERT INTO tenant_memberships (id, tenant_id, user_id, status) VALUES (@membershipId, @Tenant, @managerId, 'active');"
            + " INSERT INTO membership_role_assignments (tenant_id, membership_id, role_key) VALUES (@Tenant, @membershipId, @role);",
            new { managerId, membershipId = Guid.NewGuid().ToString(), email = $"manager-{managerId[..8]}@example.test", role = TenantRoles.BranchManager, world.Ids.Tenant });
        try
        {
            // An owner saves a card; an administrator then sees the bill but not the card (ADR 24).
            var owner = TestData.RecentToken(world.Ids.Owner);
            await db.ExecuteAsync("UPDATE tenant_subscriptions SET card_token = 'tok', card_label = 'Visa 4242' WHERE tenant_id = @Tenant", new { world.Ids.Tenant });
            var mine = await SendAsync(HttpMethod.Get, Billing, owner);
            Assert.True(mine.Body.GetProperty("can_manage").GetBoolean());
            Assert.Equal("Visa 4242", mine.Body.GetProperty("subscription").GetProperty("card_label").GetString());

            var admin = TestData.RecentToken(userId);
            var seen = await SendAsync(HttpMethod.Get, Billing, admin);
            Assert.Equal(HttpStatusCode.OK, seen.Status);
            Assert.False(seen.Body.GetProperty("can_manage").GetBoolean());
            Assert.Equal(JsonValueKind.Null, seen.Body.GetProperty("subscription").GetProperty("card_label").ValueKind);
            Assert.Empty(seen.Body.GetProperty("test_cards").EnumerateArray());
            Assert.True(seen.Body.GetProperty("next_charge_cents").GetInt32() > 0);
            Assert.DoesNotContain("4242", seen.Body.GetRawText(), StringComparison.Ordinal);
            using (var pdf = await GetAsync($"{Billing}/invoices/{Guid.NewGuid()}/pdf", admin))
            {
                Assert.Equal(HttpStatusCode.NotFound, pdf.StatusCode);
            }

            // A branch manager sees neither; the bill is the whole company's.
            var manager = TestData.RecentToken(managerId);
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Get, Billing, manager)).Status);
            using (var pdf = await GetAsync($"{Billing}/invoices/{Guid.NewGuid()}/pdf", manager))
            {
                Assert.Equal(HttpStatusCode.Forbidden, pdf.StatusCode);
            }
            await db.ExecuteAsync("UPDATE tenant_subscriptions SET card_token = NULL, card_label = NULL WHERE tenant_id = @Tenant", new { world.Ids.Tenant });

            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Post, $"{Billing}/cancel", admin)).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Post, $"{Billing}/resume", admin)).Status);

            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Put, $"{Billing}/card", admin, new { test_card = DemoCards.Approve })).Status);
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, $"{Billing}/standing", admin)).Status);

            Assert.Equal(CycleStep.MarkPastDue, await CycleAsync(world.Ids.Tenant, DateTime.UtcNow));
            // The owner is told the trial ended without a card; the administrator is not an owner.
            var emailed = (await db.QueryAsync<string>(
                "SELECT to_email FROM email_outbox WHERE tenant_id = @Tenant AND kind = 'billing.trial_ended'", new { world.Ids.Tenant })).ToList();
            var ownerEmail = await db.ExecuteScalarAsync<string>("SELECT email FROM users WHERE id = @Owner", new { world.Ids.Owner });
            Assert.Equal([ownerEmail!], emailed);
            var standing = await SendAsync(HttpMethod.Get, $"{Billing}/standing", admin);
            Assert.Equal(BillingStandings.Grace, standing.Body.GetProperty("standing").GetString());
            Assert.Equal(13, standing.Body.GetProperty("grace_days_left").GetInt32());

            // Resuming without a card is refused; nothing is charged.
            var resume = await SendAsync(HttpMethod.Post, $"{Billing}/resume", TestData.RecentToken(world.Ids.Owner));
            Assert.Equal(HttpStatusCode.Conflict, resume.Status);
            Assert.Equal("card_required", resume.Body.GetProperty("code").GetString());
            Assert.Equal(0, await InvoicesAsync(db, world.Ids.Tenant));
        }
        finally
        {
            await db.ExecuteAsync("DELETE FROM users WHERE id IN (@userId, @managerId)", new { userId, managerId });
        }
    }

    [Fact]
    public async Task The_platform_sees_billing_and_only_billing_staff_switch_complimentary()
    {
        await using var world = await TenantWorld.CreateAsync(api);
        await using var db = await api.OpenDatabaseAsync();
        var billingUser = await CreatePlatformUserAsync(db, PlatformRoles.Billing);
        var supportUser = await CreatePlatformUserAsync(db, PlatformRoles.Support);
        try
        {
            var billing = TestData.MfaToken(billingUser);
            var support = TestData.MfaToken(supportUser);
            var path = $"/api/v1/platform/companies/{world.Ids.Tenant}/billing";

            // A company with no subscription row is complimentary.
            var seen = await SendAsync(HttpMethod.Get, path, support);
            Assert.Equal(HttpStatusCode.OK, seen.Status);
            Assert.Equal("complimentary", seen.Body.GetProperty("subscription").GetProperty("status").GetString());
            Assert.False(seen.Body.GetProperty("can_manage").GetBoolean());
            Assert.Equal(0, seen.Body.GetProperty("test_cards").GetArrayLength());
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Get, $"/api/v1/platform/companies/{Guid.NewGuid()}/billing", support)).Status);

            // Any reader of companies opens an invoice PDF; an invoice of another company is not found.
            using (var pdf = await GetAsync($"{path}/invoices/{world.Ids.BillingInvoice}/pdf", support))
            {
                Assert.Equal(HttpStatusCode.OK, pdf.StatusCode);
                Assert.Equal("application/pdf", pdf.Content.Headers.ContentType?.MediaType);
            }

            using (var other = await GetAsync($"/api/v1/platform/companies/{Guid.NewGuid()}/billing/invoices/{world.Ids.BillingInvoice}/pdf", support))
            {
                Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
            }

            var body = new { complimentary = false, reason = "Trial agreed with the owner" };
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Put, $"{path}/complimentary", support, body)).Status);
            Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Put, $"{path}/complimentary", billing, new { complimentary = false, reason = "x" })).Status);
            Assert.Equal(HttpStatusCode.NotFound,
                (await SendAsync(HttpMethod.Put, $"/api/v1/platform/companies/{Guid.NewGuid()}/billing/complimentary", billing, body)).Status);

            // Ending complimentary starts a fresh 14-day trial, audited with the reason.
            var ended = await SendAsync(HttpMethod.Put, $"{path}/complimentary", billing, body);
            Assert.Equal(HttpStatusCode.OK, ended.Status);
            Assert.Equal("trialing", ended.Body.GetProperty("subscription").GetProperty("status").GetString());
            Assert.False(ended.Body.GetProperty("can_manage").GetBoolean());
            var trialEnd = ended.Body.GetProperty("subscription").GetProperty("trial_ends_at").GetDateTimeOffset().UtcDateTime;
            Assert.InRange(trialEnd, DateTime.UtcNow.AddDays(14).AddMinutes(-5), DateTime.UtcNow.AddDays(14).AddMinutes(5));
            Assert.Equal("Trial agreed with the owner", await db.ExecuteScalarAsync<string>(
                "SELECT reason FROM platform_audit_events WHERE target_tenant_id = @Tenant AND action = 'tenant.billing.complimentary'", new { world.Ids.Tenant }));

            var back = await SendAsync(HttpMethod.Put, $"{path}/complimentary", billing, new { complimentary = true, reason = "Partner company" });
            Assert.Equal("complimentary", back.Body.GetProperty("subscription").GetProperty("status").GetString());

            // A complimentary company has nothing to pay or cancel.
            var cancel = await SendAsync(HttpMethod.Post, $"{Billing}/cancel", TestData.RecentToken(world.Ids.Owner));
            Assert.Equal(HttpStatusCode.Conflict, cancel.Status);
            Assert.Equal("not_billable", cancel.Body.GetProperty("code").GetString());
        }
        finally
        {
            await db.ExecuteAsync("""
                DELETE FROM platform_audit_events WHERE target_tenant_id = @Tenant;
                DELETE FROM platform_staff_assignments WHERE user_id IN (@billingUser, @supportUser);
                DELETE FROM users WHERE id IN (@billingUser, @supportUser);
                """, new { world.Ids.Tenant, billingUser, supportUser });
        }
    }

    private async Task<HttpResponseMessage> GetAsync(string path, string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await api.CreateClient().SendAsync(request, Cancel);
    }

    private static Task<int> StartTrialAsync(MySqlConnection db, string tenantId, DateTime trialEndsAt) =>
        db.ExecuteAsync("""
            INSERT INTO tenant_subscriptions (tenant_id, plan_id, status, trial_ends_at)
            SELECT @tenantId, id, 'trialing', @trialEndsAt FROM billing_plans WHERE code = 'standard'
            """, new { tenantId, trialEndsAt });

    /// <summary>Drops the sample invoice every test company has (for the cross-tenant matrix), so counts start at zero.</summary>
    private static Task<int> ClearInvoicesAsync(MySqlConnection db, string tenantId) =>
        db.ExecuteAsync("DELETE FROM billing_invoices WHERE tenant_id = @tenantId", new { tenantId });

    private static Task<int> InvoicesAsync(MySqlConnection db, string tenantId) =>
        db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM billing_invoices WHERE tenant_id = @tenantId", new { tenantId });

    private static async Task<string> CreatePlatformUserAsync(MySqlConnection db, string role)
    {
        var id = Guid.NewGuid().ToString();
        await db.ExecuteAsync("""
            INSERT INTO users (id, email, password_hash, first_name, last_name) VALUES (@id, @email, 'x', 'Platform', 'Billing');
            INSERT INTO platform_staff_assignments (user_id, role_key) VALUES (@id, @role);
            """, new { id, email = $"platform-{id[..8]}@example.test", role });
        return id;
    }

    /// <summary>Runs one company's renewal as the cycle would at <paramref name="now"/>.</summary>
    private async Task<CycleStep> CycleAsync(string tenantId, DateTime now)
    {
        await using var scope = api.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IBillingRepository>()
            .RunCycleAsync(tenantId, new DemoBillingProvider(), now, Mail, Cancel);
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> BookAsync(TenantIds ids)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/reservations")
        {
            Content = JsonContent.Create(new
            {
                car_id = ids.Car,
                pickup_location = ids.Location,
                dropoff_location = ids.Location,
                pickup_date = "2034-03-01T10:00:00",
                dropoff_date = "2034-03-04T10:00:00",
                guest_name = "Billing",
                guest_email = "billing@example.test",
                guest_phone = "+38344111222",
            }),
        };
        request.Headers.Add(StorefrontEdge.HostHeader, ids.Host);
        request.Headers.Add(StorefrontEdge.KeyHeader, ApiFixture.StorefrontEdgeKey);
        return await ReadAsync(await api.CreateClient().SendAsync(request, Cancel));
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(HttpMethod method, string path, string token, object? body = null)
    {
        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        return await ReadAsync(await api.CreateClient().SendAsync(request, Cancel));
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> ReadAsync(HttpResponseMessage response)
    {
        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(Cancel);
            return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
        }
    }
}
