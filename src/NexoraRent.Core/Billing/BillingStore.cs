using NexoraRent.Core.Platform;

namespace NexoraRent.Core.Billing;

/// <summary>One charge attempt, paid or failed, with the prices and branch count it used.</summary>
public sealed record BillingInvoice(
    string Id,
    string Number,
    DateTime PeriodStart,
    DateTime PeriodEnd,
    int BranchCount,
    int BasePriceCents,
    int BranchPriceCents,
    int TotalCents,
    string Currency,
    string Status,
    string? FailureReason,
    DateTime CreatedAt);

/// <summary>A company's billing as its owner (or the platform) sees it.</summary>
public sealed record BillingOverview(BillingPlan Plan, Subscription Subscription, int ActiveBranches, IReadOnlyList<BillingInvoice> Invoices);

public enum BillingChangeStatus
{
    Changed,

    /// <summary>The company is complimentary: there is nothing to pay or cancel.</summary>
    NotBillable,

    /// <summary>The company owes or has cancelled and has no card to charge.</summary>
    CardRequired,

    /// <summary>The card was charged and declined; the subscription is past due.</summary>
    Declined,

    /// <summary>No company with that id (platform routes).</summary>
    NotFound,

    /// <summary>No price list exists, so no subscription can be made.</summary>
    NoPlan,
}

/// <summary>Subscriptions, invoices and the renewal cycle of ADR 21.</summary>
public interface IBillingRepository
{
    /// <summary>The company's plan, subscription, active branches and recent invoices; null when there is no such company or no plan at all.</summary>
    Task<BillingOverview?> GetAsync(string tenantId, CancellationToken cancellationToken);

    /// <summary>The company's subscription; a complimentary one when it has none.</summary>
    Task<Subscription> FindSubscriptionAsync(string tenantId, CancellationToken cancellationToken);

    /// <summary>Saves the card; a company that owes or has cancelled is charged with it at once.</summary>
    Task<BillingChangeStatus> SaveCardAsync(string tenantId, SavedCard card, IBillingProvider provider, DateTime now, CancellationToken cancellationToken);

    /// <summary>Ends the subscription at the end of the trial or period; a debt ends at once.</summary>
    Task<BillingChangeStatus> CancelAsync(string tenantId, CancellationToken cancellationToken);

    /// <summary>Takes back a cancellation; a cancelled or past-due company is charged with its saved card.</summary>
    Task<BillingChangeStatus> ResumeAsync(string tenantId, IBillingProvider provider, DateTime now, CancellationToken cancellationToken);

    /// <summary>Companies whose trial or period has ended, oldest first.</summary>
    Task<IReadOnlyList<string>> DueAsync(DateTime now, int limit, CancellationToken cancellationToken);

    /// <summary>
    /// Moves one company's subscription on if something is due, under a row lock; returns what was
    /// done. With <paramref name="mail"/>, a failed renewal or a trial ended without a card queues an
    /// email to each owner in the same transaction (ADR 22).
    /// </summary>
    Task<CycleStep> RunCycleAsync(string tenantId, IBillingProvider provider, DateTime now, BillingMail? mail, CancellationToken cancellationToken);

    /// <summary>One invoice of the company with what its PDF prints; null when the company has no such invoice.</summary>
    Task<BillingInvoiceDocument?> InvoiceDocumentAsync(string tenantId, string invoiceId, CancellationToken cancellationToken);

    /// <summary>The platform turns complimentary on or off, with a written reason, audited (ADR 9).</summary>
    Task<BillingChangeStatus> SetComplimentaryAsync(PlatformActor actor, string tenantId, bool complimentary, string reason, DateTime now, CancellationToken cancellationToken);
}
