using NexoraRent.Core.Billing;

namespace NexoraRent.Api;

/// <summary>
/// Which payment provider bills the companies (ADR 21), from <c>Billing:Provider</c>
/// (<c>Billing__Provider</c>). <c>demo</c> is the default in Development; elsewhere billing is off
/// unless a provider is set on purpose. With billing off nothing is charged and every company's
/// standing is <c>ok</c>. <c>Billing:Seller:Name</c>, <c>:Address</c> and <c>:Email</c> head every
/// invoice PDF (ADR 22).
/// </summary>
internal sealed class BillingSettings(IBillingProvider? provider, BillingSeller? seller = null)
{
    public IBillingProvider? Provider { get; } = provider;

    public BillingSeller Seller { get; } = seller ?? BillingSeller.Default;

    public bool On => Provider is not null;

    public static BillingSettings Load(IConfiguration configuration, IHostEnvironment environment)
    {
        var name = configuration["Billing:Provider"]?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            name = environment.IsDevelopment() ? DemoBillingProvider.ProviderName : "none";
        }

        var seller = new BillingSeller(
            Text(configuration["Billing:Seller:Name"]) ?? BillingSeller.DefaultName,
            Text(configuration["Billing:Seller:Address"]),
            Text(configuration["Billing:Seller:Email"]));

        return name.ToLowerInvariant() switch
        {
            DemoBillingProvider.ProviderName => new BillingSettings(new DemoBillingProvider(), seller),
            "none" => new BillingSettings(null, seller),
            _ => throw new InvalidOperationException($"Unknown Billing:Provider \"{name}\": use \"demo\" or \"none\""),
        };
    }

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>The company's standing now; <c>ok</c> for every company while billing is off.</summary>
    public async Task<Standing> StandingAsync(IBillingRepository repository, string tenantId, DateTime now, CancellationToken cancellationToken) =>
        On
            ? BillingRules.StandingOf(await repository.FindSubscriptionAsync(tenantId, cancellationToken), now, billingOn: true)
            : BillingRules.StandingOf(Subscription.Complimentary(tenantId, string.Empty), now, billingOn: false);
}
