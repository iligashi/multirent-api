using NexoraRent.Core.Documents;

namespace NexoraRent.Core.Billing;

/// <summary>Where billing emails send the owner: the admin app's address (the first <c>CLIENT_URL</c>).</summary>
public sealed record BillingMail(string AppUrl)
{
    public string BillingUrl => AppUrl.TrimEnd('/') + "/admin/billing";
}

public static class BillingEmailKinds
{
    public const string ChargeFailed = "billing.charge_failed";
    public const string TrialEnded = "billing.trial_ended";
    public const string CardMissing = "billing.card_missing";
}

/// <summary>
/// The emails the renewal cycle sends a company's owners (ADR 22), in English and Albanian: a
/// renewal charge that failed, a trial that ended without a card, and a renewal due with no card
/// to charge. Each says when online bookings pause and links to the billing page.
/// </summary>
public static class BillingEmails
{
    public static (string Subject, string Body) ChargeFailed(
        string companyName, string invoiceNumber, int totalCents, string currency, DateTime pausesOn, BillingMail mail, bool demo)
    {
        ArgumentNullException.ThrowIfNull(companyName);
        ArgumentNullException.ThrowIfNull(mail);
        var amount = BillingMoney.Format(totalCents, currency);
        var date = BillingInvoicePdf.Date(pausesOn);
        var albanianDate = AlbanianDate(pausesOn);
        var body = $"""
            The MultiRent payment of {amount} for {companyName} failed (invoice {invoiceNumber}).

            Please pay with a working card before {date}. After that date, online bookings on your
            website pause until the bill is paid. Your staff can keep working in the admin.

            Pay now: {mail.BillingUrl}

            ---

            Pagesa e MultiRent prej {amount} për {companyName} dështoi (fatura {invoiceNumber}).

            Ju lutem paguani me një kartelë që funksionon para datës {albanianDate}. Pas kësaj date, rezervimet
            online në faqen tuaj ndalen derisa të paguhet fatura. Stafi mund të vazhdojë punën në admin.

            Paguaj tani: {mail.BillingUrl}
            {Demo(demo)}
            """;
        return ($"MultiRent payment failed for {OneLine(companyName)} / Pagesa dështoi", body);
    }

    public static (string Subject, string Body) TrialEnded(string companyName, int nextCents, string currency, DateTime pausesOn, BillingMail mail, bool demo)
    {
        ArgumentNullException.ThrowIfNull(companyName);
        ArgumentNullException.ThrowIfNull(mail);
        var amount = BillingMoney.Format(nextCents, currency);
        var date = BillingInvoicePdf.Date(pausesOn);
        var albanianDate = AlbanianDate(pausesOn);
        var body = $"""
            The free MultiRent trial of {companyName} has ended and no card is saved.

            Add a card before {date} to keep taking online bookings; the first month is {amount}.
            After that date, online bookings on your website pause until the bill is paid.

            Add a card: {mail.BillingUrl}

            ---

            Prova falas e MultiRent për {companyName} ka përfunduar dhe nuk ka kartelë të ruajtur.

            Shtoni një kartelë para datës {albanianDate} që të vazhdoni të merrni rezervime online; muaji i
            parë kushton {amount}. Pas kësaj date, rezervimet online ndalen derisa të paguhet fatura.

            Shto kartelë: {mail.BillingUrl}
            {Demo(demo)}
            """;
        return ($"Your MultiRent trial has ended for {OneLine(companyName)} / Prova ka përfunduar", body);
    }

    public static (string Subject, string Body) CardMissing(string companyName, int nextCents, string currency, DateTime pausesOn, BillingMail mail, bool demo)
    {
        ArgumentNullException.ThrowIfNull(companyName);
        ArgumentNullException.ThrowIfNull(mail);
        var amount = BillingMoney.Format(nextCents, currency);
        var date = BillingInvoicePdf.Date(pausesOn);
        var albanianDate = AlbanianDate(pausesOn);
        var body = $"""
            The MultiRent renewal of {companyName} is due ({amount}), but there is no card we can charge.

            Add a card before {date} to keep taking online bookings. After that date, online bookings
            on your website pause until the bill is paid. Your staff can keep working in the admin.

            Add a card: {mail.BillingUrl}

            ---

            Rinovimi i MultiRent për {companyName} është për t'u paguar ({amount}), por nuk ka kartelë që mund të ngarkojmë.

            Shtoni një kartelë para datës {albanianDate} që të vazhdoni të merrni rezervime online. Pas kësaj date,
            rezervimet online ndalen derisa të paguhet fatura. Stafi mund të vazhdojë punën në admin.

            Shto kartelë: {mail.BillingUrl}
            {Demo(demo)}
            """;
        return ($"MultiRent renewal due, no card for {OneLine(companyName)} / Rinovimi pa kartelë", body);
    }

    // 19.12.2026: the date as Albanian readers write it, with no English month name.
    private static string AlbanianDate(DateTime value) => value.ToString("dd'.'MM'.'yyyy", System.Globalization.CultureInfo.InvariantCulture);

    private static string Demo(bool demo) =>
        demo ? "\n(Demo billing: no real money is charged. / Faturim demo: nuk merren para të vërteta.)" : string.Empty;

    // A subject is one line; a company name never breaks it.
    private static string OneLine(string text) => text.ReplaceLineEndings(" ").Trim();
}
