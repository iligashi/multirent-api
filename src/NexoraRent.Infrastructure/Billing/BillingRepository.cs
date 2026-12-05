using System.Text.Json;
using Dapper;
using MySqlConnector;
using NexoraRent.Core.Billing;
using NexoraRent.Core.Email;
using NexoraRent.Core.Platform;
using NexoraRent.Core.Tenancy;
using NexoraRent.Infrastructure.Data;
using NexoraRent.Infrastructure.Email;

namespace NexoraRent.Infrastructure.Billing;

/// <summary>
/// Subscriptions and invoices of ADR 21. Every change to a subscription locks its row
/// (<c>FOR UPDATE</c>) for the whole change, the charge included, so two API instances or two
/// clicks cannot charge one month twice.
/// </summary>
public sealed class BillingRepository(MySqlConnectionFactory connections) : IBillingRepository
{
    /// <summary>The plan a company without a subscription row would be on.</summary>
    private const string DefaultPlanCode = "standard";

    private const int InvoicesShown = 24;

    private const string SubscriptionColumns = """
        tenant_id, plan_id, status, trial_ends_at, current_period_start, current_period_end, past_due_since,
        cancel_at_period_end, provider, card_token, card_label
        """;

    private const string PlanColumns = "id, code, name, currency, base_price_cents, branch_price_cents";

    public async Task<BillingOverview?> GetAsync(string tenantId, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        if (await connection.ExecuteScalarAsync<long>(new CommandDefinition(
                "SELECT COUNT(*) FROM tenants WHERE id = @tenantId", new { tenantId }, cancellationToken: cancellationToken)) == 0)
        {
            return null;
        }

        var subscription = await SubscriptionAsync(connection, null, tenantId, forUpdate: false, cancellationToken);
        var plan = subscription is null
            ? await DefaultPlanAsync(connection, null, cancellationToken)
            : await PlanAsync(connection, null, subscription.PlanId, cancellationToken);
        if (plan is null)
        {
            return null;
        }

        var branches = await ActiveBranchesAsync(connection, null, tenantId, cancellationToken);
        var invoices = await connection.QueryAsync<InvoiceRow>(new CommandDefinition($"""
            SELECT id, seq, period_start, period_end, branch_count, base_price_cents, branch_price_cents, total_cents,
                   currency, status, failure_reason, created_at
            FROM billing_invoices WHERE tenant_id = @tenantId
            ORDER BY seq DESC LIMIT {InvoicesShown}
            """, new { tenantId }, cancellationToken: cancellationToken));

        return new BillingOverview(
            plan,
            subscription ?? Subscription.Complimentary(tenantId, plan.Id),
            branches,
            invoices.Select(row => row.ToInvoice()).ToList());
    }

    public async Task<Subscription> FindSubscriptionAsync(string tenantId, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        return await SubscriptionAsync(connection, null, tenantId, forUpdate: false, cancellationToken)
            ?? Subscription.Complimentary(tenantId, string.Empty);
    }

    public async Task<BillingChangeStatus> SaveCardAsync(
        string tenantId, SavedCard card, IBillingProvider provider, DateTime now, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var subscription = await SubscriptionAsync(connection, transaction, tenantId, forUpdate: true, cancellationToken);
        if (subscription is null || subscription.Status == SubscriptionStatuses.Complimentary)
        {
            return BillingChangeStatus.NotBillable;
        }

        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE tenant_subscriptions SET provider = @Name, card_token = @Token, card_label = @Label WHERE tenant_id = @tenantId
            """, new { provider.Name, card.Token, card.Label, tenantId }, transaction, cancellationToken: cancellationToken));

        var status = BillingChangeStatus.Changed;
        if (BillingRules.ChargeOnCardSave(subscription))
        {
            var withCard = subscription with { Provider = provider.Name, CardToken = card.Token, CardLabel = card.Label };
            status = (await ChargeAsync(connection, transaction, withCard, provider, now, cancellationToken)).Approved
                ? BillingChangeStatus.Changed
                : BillingChangeStatus.Declined;
        }

        await transaction.CommitAsync(cancellationToken);
        return status;
    }

    public async Task<BillingChangeStatus> CancelAsync(string tenantId, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var subscription = await SubscriptionAsync(connection, transaction, tenantId, forUpdate: true, cancellationToken);
        if (subscription is null || subscription.Status == SubscriptionStatuses.Complimentary)
        {
            return BillingChangeStatus.NotBillable;
        }

        var sql = subscription.Status switch
        {
            SubscriptionStatuses.Trialing or SubscriptionStatuses.Active =>
                "UPDATE tenant_subscriptions SET cancel_at_period_end = true WHERE tenant_id = @tenantId",
            // A debt is not left running: the subscription ends now, and so does the debt.
            SubscriptionStatuses.PastDue =>
                "UPDATE tenant_subscriptions SET status = 'canceled', past_due_since = NULL, cancel_at_period_end = false WHERE tenant_id = @tenantId",
            _ => null,
        };

        if (sql is not null)
        {
            await connection.ExecuteAsync(new CommandDefinition(sql, new { tenantId }, transaction, cancellationToken: cancellationToken));
        }

        await transaction.CommitAsync(cancellationToken);
        return BillingChangeStatus.Changed;
    }

    public async Task<BillingChangeStatus> ResumeAsync(string tenantId, IBillingProvider provider, DateTime now, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var subscription = await SubscriptionAsync(connection, transaction, tenantId, forUpdate: true, cancellationToken);
        if (subscription is null || subscription.Status == SubscriptionStatuses.Complimentary)
        {
            return BillingChangeStatus.NotBillable;
        }

        BillingChangeStatus status;
        if (subscription.Status is SubscriptionStatuses.Trialing or SubscriptionStatuses.Active)
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE tenant_subscriptions SET cancel_at_period_end = false WHERE tenant_id = @tenantId",
                new { tenantId }, transaction, cancellationToken: cancellationToken));
            status = BillingChangeStatus.Changed;
        }
        else if (!Chargeable(subscription, provider))
        {
            return BillingChangeStatus.CardRequired;
        }
        else
        {
            status = (await ChargeAsync(connection, transaction, subscription, provider, now, cancellationToken)).Approved
                ? BillingChangeStatus.Changed
                : BillingChangeStatus.Declined;
        }

        await transaction.CommitAsync(cancellationToken);
        return status;
    }

    public async Task<IReadOnlyList<string>> DueAsync(DateTime now, int limit, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        // Only open companies: a suspended or closed one is not charged.
        return (await connection.QueryAsync<string>(new CommandDefinition("""
            SELECT s.tenant_id FROM tenant_subscriptions s
            JOIN tenants t ON t.id = s.tenant_id AND t.status IN ('trial', 'active')
            WHERE (s.status = 'trialing' AND s.trial_ends_at <= @now)
               OR (s.status = 'active' AND s.current_period_end <= @now)
            ORDER BY COALESCE(s.trial_ends_at, s.current_period_end)
            LIMIT @limit
            """, new { now, limit }, cancellationToken: cancellationToken))).ToList();
    }

    public async Task<CycleStep> RunCycleAsync(string tenantId, IBillingProvider provider, DateTime now, BillingMail? mail, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var subscription = await SubscriptionAsync(connection, transaction, tenantId, forUpdate: true, cancellationToken);
        if (subscription is null)
        {
            return CycleStep.None;
        }

        // A card saved with another provider (a demo card once a live provider is on) is no card.
        if (!Chargeable(subscription, provider))
        {
            subscription = subscription with { CardToken = null };
        }

        var step = BillingRules.Due(subscription, now);
        // Bookings pause this long after the company first fell behind (ADR 21).
        var pausesOn = (subscription.PastDueSince ?? BillingRules.EndedAt(subscription, now)) + BillingRules.GracePeriod;
        switch (step)
        {
            case CycleStep.Charge:
                var charged = await ChargeAsync(connection, transaction, subscription, provider, now, cancellationToken);
                if (!charged.Approved && mail is not null)
                {
                    await EmailOwnersAsync(
                        connection, transaction, tenantId, BillingEmailKinds.ChargeFailed, charged.InvoiceId, now,
                        company => BillingEmails.ChargeFailed(
                            company, BillingRules.InvoiceNumber(charged.Seq), charged.TotalCents, charged.Currency, pausesOn, mail, !provider.IsLive),
                        cancellationToken);
                }

                break;
            case CycleStep.MarkPastDue:
                await connection.ExecuteAsync(new CommandDefinition("""
                    UPDATE tenant_subscriptions SET status = 'past_due', past_due_since = COALESCE(past_due_since, @since)
                    WHERE tenant_id = @tenantId
                    """, new { tenantId, since = BillingRules.EndedAt(subscription, now) }, transaction, cancellationToken: cancellationToken));
                // A trial that ended, or a renewal due, with no card this provider can charge: the owners
                // hear of it now, not when bookings pause.
                if (mail is not null && subscription.Status is SubscriptionStatuses.Trialing or SubscriptionStatuses.Active)
                {
                    var plan = await PlanAsync(connection, transaction, subscription.PlanId, cancellationToken)
                        ?? throw new InvalidOperationException($"Subscription of {tenantId} names a missing plan");
                    var amount = plan.AmountCents(await ActiveBranchesAsync(connection, transaction, tenantId, cancellationToken));
                    var trial = subscription.Status == SubscriptionStatuses.Trialing;
                    await EmailOwnersAsync(
                        connection, transaction, tenantId, trial ? BillingEmailKinds.TrialEnded : BillingEmailKinds.CardMissing,
                        $"{tenantId}:{BillingRules.EndedAt(subscription, now):yyyyMMddHHmmss}", now,
                        company => trial
                            ? BillingEmails.TrialEnded(company, amount, plan.Currency, pausesOn, mail, !provider.IsLive)
                            : BillingEmails.CardMissing(company, amount, plan.Currency, pausesOn, mail, !provider.IsLive),
                        cancellationToken);
                }

                break;
            case CycleStep.Cancel:
                await connection.ExecuteAsync(new CommandDefinition(
                    "UPDATE tenant_subscriptions SET status = 'canceled', cancel_at_period_end = false WHERE tenant_id = @tenantId",
                    new { tenantId }, transaction, cancellationToken: cancellationToken));
                break;
            case CycleStep.None:
                return step;
        }

        await transaction.CommitAsync(cancellationToken);
        return step;
    }

    public async Task<BillingChangeStatus> SetComplimentaryAsync(
        PlatformActor actor, string tenantId, bool complimentary, string reason, DateTime now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var exists = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT COUNT(*) FROM tenants WHERE id = @tenantId FOR UPDATE", new { tenantId }, transaction, cancellationToken: cancellationToken));
        if (exists == 0)
        {
            return BillingChangeStatus.NotFound;
        }

        var subscription = await SubscriptionAsync(connection, transaction, tenantId, forUpdate: true, cancellationToken);
        var planId = subscription?.PlanId ?? (await DefaultPlanAsync(connection, transaction, cancellationToken))?.Id;
        if (planId is null)
        {
            return BillingChangeStatus.NoPlan;
        }

        var before = subscription?.Status ?? SubscriptionStatuses.Complimentary;
        var after = complimentary ? SubscriptionStatuses.Complimentary : SubscriptionStatuses.Trialing;

        // Ending complimentary gives a fresh trial: the company has 14 days to save a card.
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO tenant_subscriptions (tenant_id, plan_id, status, trial_ends_at)
            VALUES (@tenantId, @planId, @after, @trialEndsAt)
            ON DUPLICATE KEY UPDATE status = VALUES(status), trial_ends_at = VALUES(trial_ends_at),
              current_period_start = NULL, current_period_end = NULL, past_due_since = NULL, cancel_at_period_end = false
            """,
            new { tenantId, planId, after, trialEndsAt = complimentary ? (DateTime?)null : now + BillingRules.TrialLength },
            transaction, cancellationToken: cancellationToken));

        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO platform_audit_events (request_id, actor_user_id, action, target_tenant_id, target_id, reason, change_summary)
            VALUES (@RequestId, @UserId, 'tenant.billing.complimentary', @tenantId, @tenantId, @reason, @summary)
            """,
            new
            {
                actor.RequestId,
                actor.UserId,
                tenantId,
                reason,
                summary = JsonSerializer.Serialize(new { complimentary, from = before, to = after }),
            },
            transaction, cancellationToken: cancellationToken));

        await transaction.CommitAsync(cancellationToken);
        return BillingChangeStatus.Changed;
    }

    /// <summary>
    /// The trialing subscription of a company the platform has just created (ADR 9), in its
    /// transaction. Without a plan (an emptied test database) there is none, and so no charge.
    /// </summary>
    public static Task StartTrialAsync(MySqlConnection connection, MySqlTransaction transaction, string tenantId, CancellationToken cancellationToken) =>
        connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO tenant_subscriptions (tenant_id, plan_id, status, trial_ends_at)
            SELECT @tenantId, id, 'trialing', DATE_ADD(UTC_TIMESTAMP(), INTERVAL @days DAY) FROM billing_plans WHERE code = @code
            """,
            new { tenantId, days = (int)BillingRules.TrialLength.TotalDays, code = DefaultPlanCode },
            transaction, cancellationToken: cancellationToken));

    private static bool Chargeable(Subscription subscription, IBillingProvider provider) =>
        subscription.HasCard && string.Equals(subscription.Provider, provider.Name, StringComparison.Ordinal);

    public async Task<BillingInvoiceDocument?> InvoiceDocumentAsync(string tenantId, string invoiceId, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        // The company's first legal entity (ADR 3) is the one billed; a company without one is billed by name.
        var row = await connection.QuerySingleOrDefaultAsync<InvoiceDocumentRow>(new CommandDefinition("""
            SELECT i.id, i.seq, i.period_start, i.period_end, i.branch_count, i.base_price_cents, i.branch_price_cents, i.total_cents,
                   i.currency, i.status, i.failure_reason, i.created_at, i.provider,
                   t.name AS company_name, l.legal_name, l.tax_number, l.address
            FROM billing_invoices i
            JOIN tenants t ON t.id = i.tenant_id
            LEFT JOIN legal_entities l ON l.id = (
              SELECT e.id FROM legal_entities e WHERE e.tenant_id = i.tenant_id ORDER BY e.created_at, e.id LIMIT 1)
            WHERE i.tenant_id = @tenantId AND i.id = @invoiceId
            """, new { tenantId, invoiceId }, cancellationToken: cancellationToken));
        return row?.ToDocument();
    }

    /// <summary>
    /// Queues an email to each active owner of the company, in the cycle's transaction: sent only if
    /// the change commits, and once per owner for each <paramref name="eventKey"/>.
    /// </summary>
    private static async Task EmailOwnersAsync(
        MySqlConnection connection, MySqlTransaction transaction, string tenantId, string kind, string eventKey, DateTime now,
        Func<string, (string Subject, string Body)> compose, CancellationToken cancellationToken)
    {
        var company = await connection.ExecuteScalarAsync<string>(new CommandDefinition(
            "SELECT name FROM tenants WHERE id = @tenantId", new { tenantId }, transaction, cancellationToken: cancellationToken)) ?? string.Empty;
        var owners = await connection.QueryAsync<OwnerRow>(new CommandDefinition("""
            SELECT DISTINCT u.id AS user_id, u.email
            FROM tenant_memberships m
            JOIN users u ON u.id = m.user_id
            JOIN membership_role_assignments a ON a.tenant_id = m.tenant_id AND a.membership_id = m.id
            WHERE m.tenant_id = @tenantId AND m.status = 'active' AND a.role_key = @owner
            """, new { tenantId, owner = TenantRoles.Owner }, transaction, cancellationToken: cancellationToken));

        var (subject, body) = compose(company);
        foreach (var owner in owners)
        {
            await EmailOutbox.EnqueueAsync(
                connection, transaction, tenantId, kind, $"{kind}:{eventKey}:{owner.UserId}", new OutgoingEmail(owner.Email, subject, body), now, cancellationToken);
        }
    }

    /// <summary>
    /// Charges the month ahead and records the invoice; on approval the subscription is active for
    /// that month, on decline it is past due.
    /// </summary>
    private static async Task<Charged> ChargeAsync(
        MySqlConnection connection, MySqlTransaction transaction, Subscription subscription, IBillingProvider provider, DateTime now,
        CancellationToken cancellationToken)
    {
        var plan = await PlanAsync(connection, transaction, subscription.PlanId, cancellationToken)
            ?? throw new InvalidOperationException($"Subscription of {subscription.TenantId} names a missing plan");
        var branches = await ActiveBranchesAsync(connection, transaction, subscription.TenantId, cancellationToken);
        var periodStart = BillingRules.PaidPeriodStart(subscription, now);
        var periodEnd = BillingRules.NextPeriodEnd(periodStart);
        var amount = plan.AmountCents(branches);

        var result = await provider.ChargeAsync(
            new ChargeRequest(
                subscription.TenantId,
                subscription.CardToken!,
                amount,
                plan.Currency,
                $"MultiRent {plan.Name}, {periodStart:yyyy-MM-dd} to {periodEnd:yyyy-MM-dd}, {branches} active branches",
                $"{subscription.TenantId}:{periodStart:O}"),
            cancellationToken);

        var invoiceId = Guid.NewGuid().ToString();
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO billing_invoices (id, tenant_id, period_start, period_end, branch_count, base_price_cents, branch_price_cents,
              total_cents, currency, status, provider, provider_reference, failure_reason)
            VALUES (@id, @TenantId, @periodStart, @periodEnd, @branches, @BasePriceCents, @BranchPriceCents,
              @amount, @Currency, @status, @Name, @Reference, @FailureReason)
            """,
            new
            {
                id = invoiceId,
                subscription.TenantId,
                periodStart,
                periodEnd,
                branches,
                plan.BasePriceCents,
                plan.BranchPriceCents,
                amount,
                plan.Currency,
                status = result.Approved ? "paid" : "failed",
                provider.Name,
                result.Reference,
                result.FailureReason,
            },
            transaction, cancellationToken: cancellationToken));
        var seq = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT seq FROM billing_invoices WHERE tenant_id = @TenantId AND id = @invoiceId",
            new { subscription.TenantId, invoiceId }, transaction, cancellationToken: cancellationToken));

        if (result.Approved)
        {
            // A first payment ends the company's trial in the platform's eyes too (ADR 9).
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE tenant_subscriptions
                SET status = 'active', current_period_start = @periodStart, current_period_end = @periodEnd,
                    past_due_since = NULL, cancel_at_period_end = false
                WHERE tenant_id = @TenantId;
                UPDATE tenants SET status = 'active' WHERE id = @TenantId AND status = 'trial';
                """, new { subscription.TenantId, periodStart, periodEnd }, transaction, cancellationToken: cancellationToken));
        }
        else
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE tenant_subscriptions SET status = 'past_due', past_due_since = COALESCE(past_due_since, @since)
                WHERE tenant_id = @TenantId
                """, new { subscription.TenantId, since = BillingRules.EndedAt(subscription, now) }, transaction, cancellationToken: cancellationToken));
        }

        return new Charged(result.Approved, invoiceId, seq, amount, plan.Currency);
    }

    /// <summary>What a charge attempt wrote: whether it was approved, and its invoice.</summary>
    private sealed record Charged(bool Approved, string InvoiceId, long Seq, int TotalCents, string Currency);

    private static async Task<Subscription?> SubscriptionAsync(
        MySqlConnection connection, MySqlTransaction? transaction, string tenantId, bool forUpdate, CancellationToken cancellationToken)
    {
        var row = await connection.QuerySingleOrDefaultAsync<SubscriptionRow>(new CommandDefinition(
            $"SELECT {SubscriptionColumns} FROM tenant_subscriptions WHERE tenant_id = @tenantId{(forUpdate ? " FOR UPDATE" : string.Empty)}",
            new { tenantId }, transaction, cancellationToken: cancellationToken));
        return row?.ToSubscription();
    }

    private static async Task<BillingPlan?> PlanAsync(MySqlConnection connection, MySqlTransaction? transaction, string planId, CancellationToken cancellationToken) =>
        (await connection.QuerySingleOrDefaultAsync<PlanRow>(new CommandDefinition(
            $"SELECT {PlanColumns} FROM billing_plans WHERE id = @planId", new { planId }, transaction, cancellationToken: cancellationToken)))?.ToPlan();

    private static async Task<BillingPlan?> DefaultPlanAsync(MySqlConnection connection, MySqlTransaction? transaction, CancellationToken cancellationToken) =>
        (await connection.QuerySingleOrDefaultAsync<PlanRow>(new CommandDefinition(
            $"SELECT {PlanColumns} FROM billing_plans WHERE code = @code", new { code = DefaultPlanCode }, transaction, cancellationToken: cancellationToken)))?.ToPlan();

    private static async Task<int> ActiveBranchesAsync(MySqlConnection connection, MySqlTransaction? transaction, string tenantId, CancellationToken cancellationToken) =>
        (int)await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT COUNT(*) FROM branches WHERE tenant_id = @tenantId AND is_active = true",
            new { tenantId }, transaction, cancellationToken: cancellationToken));

    private static DateTime? Utc(DateTime? value) => value is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null;

    private sealed class SubscriptionRow
    {
        public string TenantId { get; init; } = string.Empty;
        public string PlanId { get; init; } = string.Empty;
        public string Status { get; init; } = string.Empty;
        public DateTime? TrialEndsAt { get; init; }
        public DateTime? CurrentPeriodStart { get; init; }
        public DateTime? CurrentPeriodEnd { get; init; }
        public DateTime? PastDueSince { get; init; }
        public bool CancelAtPeriodEnd { get; init; }
        public string? Provider { get; init; }
        public string? CardToken { get; init; }
        public string? CardLabel { get; init; }

        public Subscription ToSubscription() => new(
            TenantId, PlanId, Status, Utc(TrialEndsAt), Utc(CurrentPeriodStart), Utc(CurrentPeriodEnd), Utc(PastDueSince),
            CancelAtPeriodEnd, Provider, CardToken, CardLabel);
    }

    private sealed class PlanRow
    {
        public string Id { get; init; } = string.Empty;
        public string Code { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public string Currency { get; init; } = string.Empty;
        public int BasePriceCents { get; init; }
        public int BranchPriceCents { get; init; }

        public BillingPlan ToPlan() => new(Id, Code, Name, Currency, BasePriceCents, BranchPriceCents);
    }

    private sealed class InvoiceRow
    {
        public string Id { get; init; } = string.Empty;
        public long Seq { get; init; }
        public DateTime PeriodStart { get; init; }
        public DateTime PeriodEnd { get; init; }
        public int BranchCount { get; init; }
        public int BasePriceCents { get; init; }
        public int BranchPriceCents { get; init; }
        public int TotalCents { get; init; }
        public string Currency { get; init; } = string.Empty;
        public string Status { get; init; } = string.Empty;
        public string? FailureReason { get; init; }
        public DateTime CreatedAt { get; init; }

        public BillingInvoice ToInvoice() => new(
            Id, BillingRules.InvoiceNumber(Seq), Utc(PeriodStart)!.Value, Utc(PeriodEnd)!.Value, BranchCount, BasePriceCents, BranchPriceCents,
            TotalCents, Currency, Status, FailureReason, Utc(CreatedAt)!.Value);
    }

    private sealed class InvoiceDocumentRow
    {
        public string Id { get; init; } = string.Empty;
        public long Seq { get; init; }
        public DateTime PeriodStart { get; init; }
        public DateTime PeriodEnd { get; init; }
        public int BranchCount { get; init; }
        public int BasePriceCents { get; init; }
        public int BranchPriceCents { get; init; }
        public int TotalCents { get; init; }
        public string Currency { get; init; } = string.Empty;
        public string Status { get; init; } = string.Empty;
        public string? FailureReason { get; init; }
        public DateTime CreatedAt { get; init; }
        public string Provider { get; init; } = string.Empty;
        public string CompanyName { get; init; } = string.Empty;
        public string? LegalName { get; init; }
        public string? TaxNumber { get; init; }
        public string? Address { get; init; }

        public BillingInvoiceDocument ToDocument() => new(
            new BillingInvoice(
                Id, BillingRules.InvoiceNumber(Seq), Utc(PeriodStart)!.Value, Utc(PeriodEnd)!.Value, BranchCount, BasePriceCents, BranchPriceCents,
                TotalCents, Currency, Status, FailureReason, Utc(CreatedAt)!.Value),
            CompanyName, LegalName, TaxNumber, Address, Provider);
    }

    private sealed class OwnerRow
    {
        public string UserId { get; init; } = string.Empty;
        public string Email { get; init; } = string.Empty;
    }
}
