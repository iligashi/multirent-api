using System.Globalization;

namespace NexoraRent.Core.Billing;

/// <summary>Who bills the companies, printed at the top of every invoice (<c>Billing:Seller:*</c>).</summary>
public sealed record BillingSeller(string Name, string? Address = null, string? Email = null)
{
    public const string DefaultName = "MultiRent";

    public static BillingSeller Default { get; } = new(DefaultName);
}

/// <summary>
/// What an invoice PDF prints (ADR 22): the charge attempt, the company it billed with its legal
/// details when it has them, and the provider that charged it (a demo charge says so).
/// </summary>
public sealed record BillingInvoiceDocument(
    BillingInvoice Invoice, string CompanyName, string? LegalName, string? TaxNumber, string? Address, string Provider)
{
    public bool IsDemo => string.Equals(Provider, DemoBillingProvider.ProviderName, StringComparison.Ordinal);
}

/// <summary>Money as invoices and emails print it: <c>€144.00</c>, or <c>USD 144.00</c> for another currency.</summary>
public static class BillingMoney
{
    public static string Format(long cents, string currency)
    {
        ArgumentNullException.ThrowIfNull(currency);
        var amount = (cents / 100m).ToString("0.00", CultureInfo.InvariantCulture);
        return string.Equals(currency, "EUR", StringComparison.OrdinalIgnoreCase) ? $"€{amount}" : $"{currency.ToUpperInvariant()} {amount}";
    }
}
