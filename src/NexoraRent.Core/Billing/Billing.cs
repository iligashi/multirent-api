using System.Text.Json;

namespace NexoraRent.Core.Billing;

/// <summary>The states of a company's subscription (ADR 21).</summary>
public static class SubscriptionStatuses
{
    public const string Trialing = "trialing";
    public const string Active = "active";
    public const string PastDue = "past_due";
    public const string Canceled = "canceled";

    /// <summary>Never charged: the company already trading, or one the platform chose not to bill.</summary>
    public const string Complimentary = "complimentary";
}

/// <summary>What a company may do, worked out from its subscription and the clock (ADR 21).</summary>
public static class BillingStandings
{
    public const string Ok = "ok";

    /// <summary>Past due, but within the grace period: a warning only.</summary>
    public const string Grace = "grace";

    /// <summary>The storefront takes no new bookings; staff keep working.</summary>
    public const string BookingsPaused = "bookings_paused";
}

/// <summary>A price list: a base fee and a fee per active branch, per month.</summary>
public sealed record BillingPlan(string Id, string Code, string Name, string Currency, int BasePriceCents, int BranchPriceCents)
{
    /// <summary>The monthly charge for <paramref name="activeBranches"/> active branches.</summary>
    public int AmountCents(int activeBranches) => checked(BasePriceCents + (BranchPriceCents * Math.Max(0, activeBranches)));
}

/// <summary>A company's subscription. Times are UTC.</summary>
public sealed record Subscription(
    string TenantId,
    string PlanId,
    string Status,
    DateTime? TrialEndsAt,
    DateTime? CurrentPeriodStart,
    DateTime? CurrentPeriodEnd,
    DateTime? PastDueSince,
    bool CancelAtPeriodEnd,
    string? Provider,
    string? CardToken,
    string? CardLabel)
{
    public bool HasCard => !string.IsNullOrEmpty(CardToken);

    /// <summary>A company with no subscription row (made by SQL, as in tests) is never charged.</summary>
    public static Subscription Complimentary(string tenantId, string planId) =>
        new(tenantId, planId, SubscriptionStatuses.Complimentary, null, null, null, null, false, null, null, null);
}

/// <summary>A company's standing and how many days of grace are left.</summary>
public sealed record Standing(string Value, int? GraceDaysLeft, bool MaySuspend)
{
    public bool BookingsPaused => Value == BillingStandings.BookingsPaused;
}

/// <summary>What the renewal cycle must do next with a subscription.</summary>
public enum CycleStep
{
    /// <summary>Nothing is due.</summary>
    None,

    /// <summary>Charge the saved card for the month ahead.</summary>
    Charge,

    /// <summary>No card to charge: the subscription is past due from <see cref="Subscription.TrialEndsAt"/> or the period's end.</summary>
    MarkPastDue,

    /// <summary>The owner cancelled: the subscription ends now.</summary>
    Cancel,
}

/// <summary>The rules of ADR 21, kept free of the database so they can be tested on their own.</summary>
public static class BillingRules
{
    public static readonly TimeSpan TrialLength = TimeSpan.FromDays(14);

    /// <summary>Past due this long, and the storefront stops taking bookings.</summary>
    public static readonly TimeSpan GracePeriod = TimeSpan.FromDays(14);

    /// <summary>Paused this long after the grace period, and a platform admin may suspend the company.</summary>
    public static readonly TimeSpan SuspendAfterPause = TimeSpan.FromDays(30);

    /// <summary>One month on from <paramref name="start"/>, as a calendar month (31 January → 28 or 29 February).</summary>
    public static DateTime NextPeriodEnd(DateTime start) => start.AddMonths(1);

    /// <summary>
    /// The company's standing at <paramref name="now"/>. With billing off (<paramref name="billingOn"/>
    /// false) every company is <c>ok</c>: nobody loses bookings because they had no way to pay.
    /// </summary>
    public static Standing StandingOf(Subscription subscription, DateTime now, bool billingOn)
    {
        if (!billingOn)
        {
            return new Standing(BillingStandings.Ok, null, false);
        }

        switch (subscription.Status)
        {
            case SubscriptionStatuses.Canceled:
                return new Standing(BillingStandings.BookingsPaused, null, false);
            case SubscriptionStatuses.PastDue:
                var since = subscription.PastDueSince ?? now;
                var pauseAt = since + GracePeriod;
                if (now < pauseAt)
                {
                    var daysLeft = (int)Math.Ceiling((pauseAt - now).TotalDays);
                    return new Standing(BillingStandings.Grace, Math.Max(1, daysLeft), false);
                }

                return new Standing(BillingStandings.BookingsPaused, 0, now >= pauseAt + SuspendAfterPause);
            default:
                // Trialing, active and complimentary. A trial or period that has run out is moved on
                // by the cycle within minutes; until then the company is not held to it.
                return new Standing(BillingStandings.Ok, null, false);
        }
    }

    /// <summary>What is due for <paramref name="subscription"/> at <paramref name="now"/>.</summary>
    public static CycleStep Due(Subscription subscription, DateTime now)
    {
        var endsAt = subscription.Status switch
        {
            SubscriptionStatuses.Trialing => subscription.TrialEndsAt,
            SubscriptionStatuses.Active => subscription.CurrentPeriodEnd,
            _ => null,
        };

        if (endsAt is not { } end || end > now)
        {
            return CycleStep.None;
        }

        if (subscription.CancelAtPeriodEnd)
        {
            return CycleStep.Cancel;
        }

        return subscription.HasCard ? CycleStep.Charge : CycleStep.MarkPastDue;
    }

    /// <summary>When the trial or period that just ended stopped: where a renewal's period, or a debt, starts.</summary>
    public static DateTime EndedAt(Subscription subscription, DateTime now) => subscription.Status switch
    {
        SubscriptionStatuses.Trialing => subscription.TrialEndsAt ?? now,
        SubscriptionStatuses.Active => subscription.CurrentPeriodEnd ?? now,
        _ => now,
    };

    /// <summary>
    /// Where the month paid for by a charge at <paramref name="now"/> starts. A renewal follows on
    /// from the period or trial that ended, so months do not drift by the cycle's delay; a company
    /// coming back from a debt or a cancellation starts from the day it pays. A renewal more than a
    /// month late (the cycle was down) also starts today, so missed months are not charged in a row.
    /// </summary>
    public static DateTime PaidPeriodStart(Subscription subscription, DateTime now)
    {
        if (subscription.Status is not (SubscriptionStatuses.Trialing or SubscriptionStatuses.Active))
        {
            return now;
        }

        var start = EndedAt(subscription, now);
        return NextPeriodEnd(start) > now ? start : now;
    }

    /// <summary>Whether saving a card should charge it at once: only when the company owes or has cancelled.</summary>
    public static bool ChargeOnCardSave(Subscription subscription) =>
        subscription.Status is SubscriptionStatuses.PastDue or SubscriptionStatuses.Canceled;

    /// <summary>Invoice numbers: <c>MR-000001</c>.</summary>
    public static string InvoiceNumber(long sequence) => $"MR-{sequence:D6}";
}

/// <summary>A demo provider's test card: one that always pays, or one that is always declined.</summary>
public static class DemoCards
{
    public const string Approve = "approve";
    public const string Decline = "decline";

    public static readonly IReadOnlyList<string> Choices = [Approve, Decline];

    public const string Message = "test_card must be \"approve\" or \"decline\"";

    /// <summary>The body's <c>test_card</c>, or the error to answer with.</summary>
    public static (string? Card, string? Error) Read(JsonElement body) =>
        body.ValueKind == JsonValueKind.Object
        && body.TryGetProperty("test_card", out var value)
        && value.ValueKind == JsonValueKind.String
        && value.GetString() is { } card
        && Choices.Contains(card, StringComparer.Ordinal)
            ? (card, null)
            : (null, Message);
}

/// <summary>The body of the platform's complimentary switch: on or off, and a written reason.</summary>
public static class ComplimentaryRequest
{
    public const string FlagMessage = "complimentary must be true or false";
    public const string ReasonMessage = "reason must be 3 to 500 characters";

    public static (bool? Complimentary, string? Reason, string? Error) Read(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object
            || !body.TryGetProperty("complimentary", out var flag)
            || flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return (null, null, FlagMessage);
        }

        var reason = body.TryGetProperty("reason", out var text) && text.ValueKind == JsonValueKind.String ? text.GetString()?.Trim() : null;
        return reason is { Length: >= 3 and <= 500 }
            ? (flag.GetBoolean(), reason, null)
            : (null, null, ReasonMessage);
    }
}

/// <summary>A charge to make: the month ahead for one company.</summary>
public sealed record ChargeRequest(string TenantId, string CardToken, int AmountCents, string Currency, string Description, string IdempotencyKey);

/// <summary>A charge's outcome: approved with the provider's reference, or declined with a reason.</summary>
public sealed record ChargeResult(bool Approved, string? Reference, string? FailureReason)
{
    public static ChargeResult Paid(string reference) => new(true, reference, null);

    public static ChargeResult Declined(string reason) => new(false, null, reason);
}

/// <summary>A saved card: the provider's token and what to show the owner.</summary>
public sealed record SavedCard(string Token, string Label);

/// <summary>
/// Takes payments (ADR 21). The API never sees a card number: a provider saves cards on its own
/// page (or, for the demo, offers test cards) and charges by token.
/// </summary>
public interface IBillingProvider
{
    /// <summary>Stored with the subscription and shown in the admin: <c>demo</c>, later <c>paddle</c>.</summary>
    string Name { get; }

    /// <summary>Whether it moves real money; the admin warns when it does not.</summary>
    bool IsLive { get; }

    Task<ChargeResult> ChargeAsync(ChargeRequest charge, CancellationToken cancellationToken);
}

/// <summary>
/// The demo provider: a test card that always approves or always declines; no money moves, no
/// account is needed. Its tokens say which card they are.
/// </summary>
public sealed class DemoBillingProvider : IBillingProvider
{
    public const string ProviderName = "demo";
    private const string TokenPrefix = "demo_card_";

    public string Name => ProviderName;

    public bool IsLive => false;

    public static SavedCard Save(string testCard) => testCard switch
    {
        DemoCards.Approve => new SavedCard(TokenPrefix + DemoCards.Approve, "Demo Visa •••• 4242 (always approved)"),
        DemoCards.Decline => new SavedCard(TokenPrefix + DemoCards.Decline, "Demo Visa •••• 0002 (always declined)"),
        _ => throw new ArgumentOutOfRangeException(nameof(testCard), testCard, DemoCards.Message),
    };

    public Task<ChargeResult> ChargeAsync(ChargeRequest charge, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(charge);
        var result = charge.CardToken == TokenPrefix + DemoCards.Approve
            ? ChargeResult.Paid($"demo_{Guid.NewGuid():N}")
            : ChargeResult.Declined("The card was declined (demo card)");
        return Task.FromResult(result);
    }
}
