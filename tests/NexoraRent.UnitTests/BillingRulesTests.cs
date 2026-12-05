using System.Text.Json;
using NexoraRent.Core.Billing;

namespace NexoraRent.UnitTests;

public class BillingRulesTests
{
    private static readonly DateTime Now = new(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);

    private static Subscription Sub(string status, DateTime? trialEnds = null, DateTime? periodEnd = null, DateTime? pastDueSince = null,
        bool cancel = false, string? card = "demo_card_approve") =>
        new("t", "p", status, trialEnds, periodEnd?.AddMonths(-1), periodEnd, pastDueSince, cancel, "demo", card, "Demo");

    [Fact]
    public void The_charge_is_the_base_fee_plus_one_fee_per_active_branch()
    {
        var plan = new BillingPlan("p", "standard", "Standard", "EUR", 4900, 1900);
        Assert.Equal(4900, plan.AmountCents(0));
        Assert.Equal(4900 + (3 * 1900), plan.AmountCents(3));
        Assert.Equal(4900, plan.AmountCents(-1));
    }

    [Fact]
    public void Past_due_is_a_warning_for_14_days_then_bookings_pause_and_after_30_more_suspension_is_allowed()
    {
        var grace = BillingRules.StandingOf(Sub(SubscriptionStatuses.PastDue, pastDueSince: Now.AddDays(-1)), Now, billingOn: true);
        Assert.Equal((BillingStandings.Grace, 13, false), (grace.Value, grace.GraceDaysLeft, grace.MaySuspend));

        var lastDay = BillingRules.StandingOf(Sub(SubscriptionStatuses.PastDue, pastDueSince: Now.AddDays(-14).AddMinutes(1)), Now, billingOn: true);
        Assert.Equal((BillingStandings.Grace, 1), (lastDay.Value, lastDay.GraceDaysLeft));

        var paused = BillingRules.StandingOf(Sub(SubscriptionStatuses.PastDue, pastDueSince: Now.AddDays(-14)), Now, billingOn: true);
        Assert.Equal((BillingStandings.BookingsPaused, false), (paused.Value, paused.MaySuspend));

        Assert.True(BillingRules.StandingOf(Sub(SubscriptionStatuses.PastDue, pastDueSince: Now.AddDays(-44)), Now, billingOn: true).MaySuspend);
        Assert.False(BillingRules.StandingOf(Sub(SubscriptionStatuses.PastDue, pastDueSince: Now.AddDays(-43)), Now, billingOn: true).MaySuspend);
    }

    [Theory]
    [InlineData(SubscriptionStatuses.Trialing, BillingStandings.Ok)]
    [InlineData(SubscriptionStatuses.Active, BillingStandings.Ok)]
    [InlineData(SubscriptionStatuses.Complimentary, BillingStandings.Ok)]
    [InlineData(SubscriptionStatuses.Canceled, BillingStandings.BookingsPaused)]
    public void Standing_follows_the_status(string status, string standing) =>
        Assert.Equal(standing, BillingRules.StandingOf(Sub(status), Now, billingOn: true).Value);

    [Fact]
    public void With_billing_off_nobody_loses_bookings()
    {
        Assert.Equal(BillingStandings.Ok, BillingRules.StandingOf(Sub(SubscriptionStatuses.Canceled), Now, billingOn: false).Value);
        Assert.Equal(BillingStandings.Ok, BillingRules.StandingOf(Sub(SubscriptionStatuses.PastDue, pastDueSince: Now.AddDays(-90)), Now, billingOn: false).Value);
    }

    [Fact]
    public void A_trial_or_period_that_ended_is_charged_marked_past_due_or_cancelled()
    {
        Assert.Equal(CycleStep.None, BillingRules.Due(Sub(SubscriptionStatuses.Trialing, trialEnds: Now.AddMinutes(1)), Now));
        Assert.Equal(CycleStep.Charge, BillingRules.Due(Sub(SubscriptionStatuses.Trialing, trialEnds: Now), Now));
        Assert.Equal(CycleStep.MarkPastDue, BillingRules.Due(Sub(SubscriptionStatuses.Trialing, trialEnds: Now, card: null), Now));
        Assert.Equal(CycleStep.Cancel, BillingRules.Due(Sub(SubscriptionStatuses.Trialing, trialEnds: Now, cancel: true), Now));
        Assert.Equal(CycleStep.Charge, BillingRules.Due(Sub(SubscriptionStatuses.Active, periodEnd: Now.AddDays(-1)), Now));
        Assert.Equal(CycleStep.None, BillingRules.Due(Sub(SubscriptionStatuses.Active, periodEnd: Now.AddDays(1)), Now));

        // Past due, cancelled and complimentary are moved on only by the owner or the platform.
        Assert.Equal(CycleStep.None, BillingRules.Due(Sub(SubscriptionStatuses.PastDue, periodEnd: Now.AddDays(-30)), Now));
        Assert.Equal(CycleStep.None, BillingRules.Due(Sub(SubscriptionStatuses.Canceled, periodEnd: Now.AddDays(-30)), Now));
        Assert.Equal(CycleStep.None, BillingRules.Due(Sub(SubscriptionStatuses.Complimentary, trialEnds: Now.AddDays(-30)), Now));
    }

    [Fact]
    public void A_renewal_follows_on_from_the_period_unless_it_is_more_than_a_month_late()
    {
        var periodEnd = Now.AddHours(-2);
        Assert.Equal(periodEnd, BillingRules.PaidPeriodStart(Sub(SubscriptionStatuses.Active, periodEnd: periodEnd), Now));
        Assert.Equal(Now, BillingRules.PaidPeriodStart(Sub(SubscriptionStatuses.Active, periodEnd: Now.AddMonths(-2)), Now));
        Assert.Equal(Now, BillingRules.PaidPeriodStart(Sub(SubscriptionStatuses.PastDue, periodEnd: periodEnd), Now));
        Assert.Equal(new DateTime(2027, 2, 28, 0, 0, 0, DateTimeKind.Utc), BillingRules.NextPeriodEnd(new DateTime(2027, 1, 31, 0, 0, 0, DateTimeKind.Utc)));
    }

    [Theory]
    [InlineData("""{"test_card":"approve"}""", "approve")]
    [InlineData("""{"test_card":"decline"}""", "decline")]
    [InlineData("""{"test_card":"4242424242424242"}""", null)]
    [InlineData("""{"test_card":1}""", null)]
    [InlineData("""{}""", null)]
    public void Only_the_two_test_cards_are_accepted(string json, string? card)
    {
        using var body = JsonDocument.Parse(json);
        Assert.Equal(card, DemoCards.Read(body.RootElement).Card);
    }

    [Theory]
    [InlineData("""{"complimentary":true,"reason":"Partner"}""", true)]
    [InlineData("""{"complimentary":false,"reason":"  ok  "}""", null)]
    [InlineData("""{"complimentary":"yes","reason":"Partner"}""", null)]
    [InlineData("""{"reason":"Partner"}""", null)]
    public void The_complimentary_switch_needs_a_flag_and_a_reason(string json, bool? complimentary)
    {
        using var body = JsonDocument.Parse(json);
        Assert.Equal(complimentary, ComplimentaryRequest.Read(body.RootElement).Complimentary);
    }

    [Fact]
    public async Task The_demo_provider_approves_only_its_approve_card()
    {
        var provider = new DemoBillingProvider();
        var approve = DemoBillingProvider.Save(DemoCards.Approve);
        var decline = DemoBillingProvider.Save(DemoCards.Decline);
        Assert.False(provider.IsLive);
        Assert.True((await provider.ChargeAsync(new ChargeRequest("t", approve.Token, 100, "EUR", "x", "k"), CancellationToken.None)).Approved);
        Assert.False((await provider.ChargeAsync(new ChargeRequest("t", decline.Token, 100, "EUR", "x", "k"), CancellationToken.None)).Approved);
        Assert.False((await provider.ChargeAsync(new ChargeRequest("t", "anything", 100, "EUR", "x", "k"), CancellationToken.None)).Approved);
    }

    [Fact]
    public void Invoice_numbers_are_padded()
    {
        Assert.Equal("MR-000042", BillingRules.InvoiceNumber(42));
    }
}
