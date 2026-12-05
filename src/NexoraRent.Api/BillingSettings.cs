using NexoraRent.Core.Billing;

namespace NexoraRent.Api;

/// <summary>
/// Which payment provider bills the companies (ADR 21), from <c>Billing:Provider</c>
/// (<c>Billing__Provider</c>). <c>demo</c> is the default in Development; elsewhere billing is off
/// unless a provider is set on purpose. With billing off nothing is charged and every company's
/// standing is <c>ok</c>.
/// </summary>
internal sealed class BillingSettings(IBillingProvider? provider)
{
    public IBillingProvider? Provider { get; } = provider;

    public bool On => Provider is not null;

    public static BillingSettings Load(IConfiguration configuration, IHostEnvironment environment)
    {
        var name = configuration["Billing:Provider"]?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            name = environment.IsDevelopment() ? DemoBillingProvider.ProviderName : "none";
        }

        return name.ToLowerInvariant() switch
        {
            DemoBillingProvider.ProviderName => new BillingSettings(new DemoBillingProvider()),
            "none" => new BillingSettings(null),
            _ => throw new InvalidOperationException($"Unknown Billing:Provider \"{name}\": use \"demo\" or \"none\""),
        };
    }

    /// <summary>The company's standing now; <c>ok</c> for every company while billing is off.</summary>
    public async Task<Standing> StandingAsync(IBillingRepository repository, string tenantId, DateTime now, CancellationToken cancellationToken) =>
        On
            ? BillingRules.StandingOf(await repository.FindSubscriptionAsync(tenantId, cancellationToken), now, billingOn: true)
            : BillingRules.StandingOf(Subscription.Complimentary(tenantId, string.Empty), now, billingOn: false);
}
