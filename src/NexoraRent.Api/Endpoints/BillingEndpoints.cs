using NexoraRent.Api.Auth;
using NexoraRent.Api.Http;
using NexoraRent.Core.Billing;
using NexoraRent.Core.Documents;
using NexoraRent.Core.Platform;
using NexoraRent.Core.Tenancy;

namespace NexoraRent.Api.Endpoints;

/// <summary>
/// MultiRent's subscription billing (ADR 21). A company's owner sees the plan, invoices and card,
/// saves a card, cancels and resumes; administrators see the plan, next charge and invoices, never
/// the card (<c>billing.view</c>, ADR 24); every staff member sees the company's standing for the
/// banner. The platform sees any company's billing and can make one complimentary.
/// </summary>
internal static class BillingEndpoints
{
    private const string OwnersOnly = "Only an owner can manage billing";
    private const string ViewersOnly = "Only owners and administrators can see billing";
    private const string RecentSignInRequired = "Confirm your password to change billing";
    private const string BillingOff = "Card payments are not set up";
    private const string NotBillable = "This company is not billed";
    private const string CardRequired = "Save a card first";
    private const string Declined = "The card was declined; the company stays past due";
    private const string NoPriceList = "Billing has no price list";
    private const string CompanyNotFound = "Company not found";
    private const string InvoiceNotFound = "Invoice not found";

    public static RouteGroupBuilder MapBillingEndpoints(this RouteGroupBuilder api)
    {
        var billing = api.MapGroup("/admin/billing").WithTags("Admin: billing").RequireStaff();
        // Says nothing about cards or amounts, so staff limited to some branches see the banner too (ADR 18).
        billing.MapGet("/standing", StandingAsync).BranchAware().WithName("AdminBillingStanding");
        billing.MapGet("/", GetAsync).RequirePermission(Permissions.BillingView, ViewersOnly).WithName("AdminGetBilling");
        billing.MapPut("/card", SaveCardAsync).RequirePermission(Permissions.BillingManage, OwnersOnly).WithName("AdminSaveBillingCard");
        billing.MapPost("/cancel", CancelAsync).RequirePermission(Permissions.BillingManage, OwnersOnly).WithName("AdminCancelBilling");
        billing.MapPost("/resume", ResumeAsync).RequirePermission(Permissions.BillingManage, OwnersOnly).WithName("AdminResumeBilling");
        billing.MapGet("/invoices/{invoiceId}/pdf", InvoicePdfAsync).RequirePermission(Permissions.BillingView, ViewersOnly).WithName("AdminBillingInvoicePdf");

        var platform = api.MapGroup("/platform/companies").WithTags("Platform").RequirePlatform();
        platform.MapGet("/{id}/billing", PlatformGetAsync)
            .RequirePlatformPermission(PlatformPermissions.TenantsRead)
            .WithName("PlatformGetCompanyBilling");
        platform.MapGet("/{id}/billing/invoices/{invoiceId}/pdf", PlatformInvoicePdfAsync)
            .RequirePlatformPermission(PlatformPermissions.TenantsRead)
            .WithName("PlatformCompanyBillingInvoicePdf");
        platform.MapPut("/{id}/billing/complimentary", SetComplimentaryAsync)
            .RequirePlatformPermission(PlatformPermissions.BillingManage)
            .WithName("PlatformSetCompanyComplimentary");

        return api;
    }

    private static Task<IResult> InvoicePdfAsync(
        string invoiceId, HttpContext context, RequestTenant tenant, IBillingRepository repository, BillingSettings settings, CancellationToken cancellationToken) =>
        PdfAsync(context, tenant.Id, invoiceId, repository, settings, cancellationToken);

    private static Task<IResult> PlatformInvoicePdfAsync(
        string id, string invoiceId, HttpContext context, IBillingRepository repository, BillingSettings settings, CancellationToken cancellationToken) =>
        PdfAsync(context, id, invoiceId, repository, settings, cancellationToken);

    /// <summary>The invoice as a PDF (ADR 22); 404 when the company has no such invoice, as for another company's.</summary>
    private static async Task<IResult> PdfAsync(
        HttpContext context, string tenantId, string invoiceId, IBillingRepository repository, BillingSettings settings, CancellationToken cancellationToken)
    {
        if (await repository.InvoiceDocumentAsync(tenantId, invoiceId, cancellationToken) is not { } document)
        {
            return ErrorHandling.Error(StatusCodes.Status404NotFound, InvoiceNotFound);
        }

        // Billing documents are not kept by browsers or proxies.
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.ContentDisposition = $"inline; filename={BillingInvoicePdf.FileName(document.Invoice.Number)}";
        return Results.Bytes(BillingInvoicePdf.Render(document, settings.Seller), "application/pdf");
    }

    private static async Task<IResult> StandingAsync(
        RequestTenant tenant, IBillingRepository repository, BillingSettings settings, TimeProvider time, CancellationToken cancellationToken)
    {
        var standing = await settings.StandingAsync(repository, tenant.Id, time.GetUtcNow().UtcDateTime, cancellationToken);
        return Results.Ok(new { standing = standing.Value, grace_days_left = standing.GraceDaysLeft });
    }

    private static async Task<IResult> GetAsync(
        HttpContext context, RequestTenant tenant, IBillingRepository repository, BillingSettings settings, TimeProvider time,
        CancellationToken cancellationToken) =>
        await OverviewAsync(tenant.Id, repository, settings, time, manages: context.Staff().Has(Permissions.BillingManage), cancellationToken) is { } overview
            ? Results.Ok(overview)
            : ErrorHandling.Error(StatusCodes.Status503ServiceUnavailable, NoPriceList);

    private static async Task<IResult> SaveCardAsync(
        HttpContext context, RequestTenant tenant, IBillingRepository repository, BillingSettings settings, TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (settings.Provider is not DemoBillingProvider provider)
        {
            return ErrorHandling.Error(StatusCodes.Status503ServiceUnavailable, BillingOff);
        }

        var (body, bodyError) = await JsonBody.ReadObjectAsync(context.Request, cancellationToken);
        if (bodyError is not null)
        {
            return bodyError;
        }

        var (testCard, error) = DemoCards.Read(body);
        if (testCard is null)
        {
            return ErrorHandling.Error(StatusCodes.Status400BadRequest, error!);
        }

        if (!context.SignedInRecently())
        {
            return RecentSignIn();
        }

        var status = await repository.SaveCardAsync(tenant.Id, DemoBillingProvider.Save(testCard), provider, time.GetUtcNow().UtcDateTime, cancellationToken);
        return await AnswerAsync(status, tenant.Id, repository, settings, time, cancellationToken);
    }

    private static async Task<IResult> CancelAsync(
        HttpContext context, RequestTenant tenant, IBillingRepository repository, BillingSettings settings, TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (!settings.On)
        {
            return ErrorHandling.Error(StatusCodes.Status503ServiceUnavailable, BillingOff);
        }

        if (!context.SignedInRecently())
        {
            return RecentSignIn();
        }

        var status = await repository.CancelAsync(tenant.Id, cancellationToken);
        return await AnswerAsync(status, tenant.Id, repository, settings, time, cancellationToken);
    }

    private static async Task<IResult> ResumeAsync(
        RequestTenant tenant, IBillingRepository repository, BillingSettings settings, TimeProvider time, CancellationToken cancellationToken)
    {
        if (settings.Provider is not { } provider)
        {
            return ErrorHandling.Error(StatusCodes.Status503ServiceUnavailable, BillingOff);
        }

        var status = await repository.ResumeAsync(tenant.Id, provider, time.GetUtcNow().UtcDateTime, cancellationToken);
        return await AnswerAsync(status, tenant.Id, repository, settings, time, cancellationToken);
    }

    private static async Task<IResult> PlatformGetAsync(
        string id, IBillingRepository repository, BillingSettings settings, TimeProvider time, CancellationToken cancellationToken) =>
        // The platform only switches complimentary status; the card and its changes stay the owner's (ADR 24).
        await OverviewAsync(id, repository, settings, time, manages: false, cancellationToken) is { } overview
            ? Results.Ok(overview)
            : ErrorHandling.Error(StatusCodes.Status404NotFound, CompanyNotFound);

    private static async Task<IResult> SetComplimentaryAsync(
        string id, HttpContext context, IBillingRepository repository, BillingSettings settings, TimeProvider time,
        CancellationToken cancellationToken)
    {
        var (body, bodyError) = await JsonBody.ReadObjectAsync(context.Request, cancellationToken);
        if (bodyError is not null)
        {
            return bodyError;
        }

        var (complimentary, reason, error) = ComplimentaryRequest.Read(body);
        if (complimentary is null)
        {
            return ErrorHandling.Error(StatusCodes.Status400BadRequest, error!);
        }

        var actor = new PlatformActor(context.Platform().UserId, context.TraceIdentifier);
        var status = await repository.SetComplimentaryAsync(actor, id, complimentary.Value, reason!, time.GetUtcNow().UtcDateTime, cancellationToken);
        return status switch
        {
            BillingChangeStatus.NotFound => ErrorHandling.Error(StatusCodes.Status404NotFound, CompanyNotFound),
            BillingChangeStatus.NoPlan => ErrorHandling.Error(StatusCodes.Status409Conflict, NoPriceList),
            _ => await PlatformGetAsync(id, repository, settings, time, cancellationToken),
        };
    }

    /// <summary>The overview after a change, or the error the change was refused with.</summary>
    private static async Task<IResult> AnswerAsync(
        BillingChangeStatus status, string tenantId, IBillingRepository repository, BillingSettings settings, TimeProvider time,
        CancellationToken cancellationToken) => status switch
    {
        // Only billing.manage reaches a change, so its answer is a manager's view.
        BillingChangeStatus.Changed => await OverviewAsync(tenantId, repository, settings, time, manages: true, cancellationToken) is { } overview
            ? Results.Ok(overview)
            : ErrorHandling.Error(StatusCodes.Status503ServiceUnavailable, NoPriceList),
        BillingChangeStatus.NotBillable => ErrorHandling.Error(StatusCodes.Status409Conflict, NotBillable, "not_billable"),
        BillingChangeStatus.CardRequired => ErrorHandling.Error(StatusCodes.Status409Conflict, CardRequired, "card_required"),
        // The card is saved and the failed invoice recorded; the owner can try another card.
        BillingChangeStatus.Declined => ErrorHandling.Error(StatusCodes.Status402PaymentRequired, Declined, "card_declined"),
        _ => throw new InvalidOperationException($"Unexpected billing change status {status}"),
    };

    // The admin app asks for the password (POST /auth/staff/reauthenticate) and sends the change again (ADR 19).
    private static IResult RecentSignIn() =>
        ErrorHandling.Error(StatusCodes.Status403Forbidden, RecentSignInRequired, "recent_sign_in_required");

    /// <summary>
    /// What the billing page shows. The card's token never leaves the API; only its label does, and
    /// only to whoever manages billing (<paramref name="manages"/>): someone who may only see it gets
    /// no card and no test cards to save, and so does the platform (ADR 24).
    /// </summary>
    private static async Task<object?> OverviewAsync(
        string tenantId, IBillingRepository repository, BillingSettings settings, TimeProvider time, bool manages,
        CancellationToken cancellationToken)
    {
        if (await repository.GetAsync(tenantId, cancellationToken) is not { } overview)
        {
            return null;
        }

        var now = time.GetUtcNow().UtcDateTime;
        var subscription = overview.Subscription;
        var standing = BillingRules.StandingOf(subscription, now, settings.On);
        var nextChargeAt = subscription.CancelAtPeriodEnd ? null : subscription.Status switch
        {
            SubscriptionStatuses.Trialing => subscription.TrialEndsAt,
            SubscriptionStatuses.Active => subscription.CurrentPeriodEnd,
            _ => null,
        };

        return new
        {
            billing_on = settings.On,
            provider = settings.Provider?.Name,
            live = settings.Provider?.IsLive ?? false,
            can_manage = manages,
            test_cards = manages && settings.Provider is DemoBillingProvider ? DemoCards.Choices : Array.Empty<string>(),
            plan = new
            {
                overview.Plan.Name,
                overview.Plan.Currency,
                base_price_cents = overview.Plan.BasePriceCents,
                branch_price_cents = overview.Plan.BranchPriceCents,
            },
            subscription = new
            {
                subscription.Status,
                trial_ends_at = subscription.TrialEndsAt,
                current_period_start = subscription.CurrentPeriodStart,
                current_period_end = subscription.CurrentPeriodEnd,
                past_due_since = subscription.PastDueSince,
                cancel_at_period_end = subscription.CancelAtPeriodEnd,
                card_label = manages ? subscription.CardLabel : null,
            },
            standing = new { value = standing.Value, grace_days_left = standing.GraceDaysLeft, may_suspend = standing.MaySuspend },
            active_branches = overview.ActiveBranches,
            next_charge_cents = overview.Plan.AmountCents(overview.ActiveBranches),
            next_charge_at = nextChargeAt,
            invoices = overview.Invoices,
        };
    }
}
