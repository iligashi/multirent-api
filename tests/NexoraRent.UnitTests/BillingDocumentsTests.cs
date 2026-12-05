using System.Text;
using NexoraRent.Core.Billing;
using NexoraRent.Core.Documents;
using NexoraRent.Core.Email;

namespace NexoraRent.UnitTests;

/// <summary>Invoice PDFs, the billing emails and the email retry schedule (ADR 22).</summary>
public class BillingDocumentsTests
{
    private static readonly Encoding Latin1 = Encoding.Latin1;

    private static readonly BillingMail Mail = new("https://admin.example.test/");

    private static BillingInvoiceDocument Document(string status = "paid", string provider = "demo", string? legalName = "Nexora Rent LLC") => new(
        new BillingInvoice(
            "i", "MR-000042", new DateTime(2026, 12, 5, 0, 0, 0, DateTimeKind.Utc), new DateTime(2027, 1, 5, 0, 0, 0, DateTimeKind.Utc),
            3, 4900, 1900, 4900 + (3 * 1900), "EUR", status, status == "paid" ? null : "card_declined",
            new DateTime(2026, 12, 5, 10, 0, 0, DateTimeKind.Utc)),
        "Nexora Rent a Car", legalName, "811234567", "Rr. Skënderbeu 1, Drenas", provider);

    [Fact]
    public void A_paid_invoice_prints_the_seller_the_company_the_lines_and_the_total()
    {
        var pdf = Latin1.GetString(BillingInvoicePdf.Render(Document(), new BillingSeller("MultiRent", "Prishtina, Kosovo", "billing@multirent.example")));

        Assert.StartsWith("%PDF", pdf, StringComparison.Ordinal);
        foreach (var text in new[]
                 {
                     "(MultiRent)", "(billing@multirent.example)", "(MR-000042)", "(Issued 05 Dec 2026)", "(Nexora Rent LLC)",
                     "(Trading as Nexora Rent a Car)", "(Tax number: 811234567)", "(Rr. Skënderbeu 1, Drenas)",
                     "(05 Dec 2026 to 05 Jan 2027)", "(PAID)", "(Monthly base fee)", "(Active branches)", "(€49.00)", "(€57.00)",
                     "(€106.00)",
                 })
        {
            Assert.Contains(Encode(text), pdf, StringComparison.Ordinal);
        }

        Assert.Contains(Encode("(Demo billing: this invoice was made with a test card. No real money was charged.)"), pdf, StringComparison.Ordinal);
        Assert.DoesNotContain("PAYMENT FAILED", pdf, StringComparison.Ordinal);
    }

    [Fact]
    public void A_failed_live_invoice_says_nothing_was_collected_and_is_not_marked_demo()
    {
        var pdf = Latin1.GetString(BillingInvoicePdf.Render(Document("failed", provider: "paddle", legalName: null), BillingSeller.Default));

        Assert.Contains("(PAYMENT FAILED)", pdf, StringComparison.Ordinal);
        Assert.Contains("Nothing was collected", pdf, StringComparison.Ordinal);
        Assert.Contains("(Nexora Rent a Car)", pdf, StringComparison.Ordinal);
        Assert.DoesNotContain("Trading as", pdf, StringComparison.Ordinal);
        Assert.DoesNotContain("Demo billing", pdf, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("MR-000042", "MR-000042.pdf")]
    [InlineData("MR/../x\r\n", "MR____x__.pdf")]
    public void The_file_name_is_safe_for_a_header(string number, string expected) =>
        Assert.Equal(expected, BillingInvoicePdf.FileName(number));

    [Theory]
    [InlineData(14400, "EUR", "€144.00")]
    [InlineData(5, "eur", "€0.05")]
    [InlineData(1999, "usd", "USD 19.99")]
    public void Money_is_printed_in_cents_precision(long cents, string currency, string expected) =>
        Assert.Equal(expected, BillingMoney.Format(cents, currency));

    [Fact]
    public void The_failed_charge_email_names_the_invoice_the_pause_date_and_the_billing_page_in_both_languages()
    {
        var (subject, body) = BillingEmails.ChargeFailed(
            "Nexora\r\nRent", "MR-000042", 14400, "EUR", new DateTime(2026, 12, 19, 0, 0, 0, DateTimeKind.Utc), Mail, demo: true);

        Assert.Equal("MultiRent payment failed for Nexora Rent / Pagesa dështoi", subject);
        Assert.Contains("€144.00", body, StringComparison.Ordinal);
        Assert.Contains("invoice MR-000042", body, StringComparison.Ordinal);
        Assert.Contains("fatura MR-000042", body, StringComparison.Ordinal);
        Assert.Contains("before 19 Dec 2026", body, StringComparison.Ordinal);
        Assert.Contains("para datës 19.12.2026", body, StringComparison.Ordinal);
        Assert.Contains("Pay now: https://admin.example.test/admin/billing", body, StringComparison.Ordinal);
        Assert.Contains("Demo billing", body, StringComparison.Ordinal);
    }

    [Fact]
    public void The_trial_email_asks_for_a_card_and_a_live_one_says_nothing_about_a_demo()
    {
        var (subject, body) = BillingEmails.TrialEnded("Nexora", 6800, "EUR", new DateTime(2026, 12, 19, 0, 0, 0, DateTimeKind.Utc), Mail, demo: false);

        Assert.StartsWith("Your MultiRent trial has ended for Nexora", subject, StringComparison.Ordinal);
        Assert.Contains("the first month is €68.00", body, StringComparison.Ordinal);
        Assert.Contains("Add a card: https://admin.example.test/admin/billing", body, StringComparison.Ordinal);
        Assert.DoesNotContain("Demo", body, StringComparison.Ordinal);
    }

    [Fact]
    public void The_no_card_email_says_the_renewal_is_due_and_when_bookings_pause()
    {
        var (subject, body) = BillingEmails.CardMissing("Nexora", 6800, "EUR", new DateTime(2026, 12, 19, 0, 0, 0, DateTimeKind.Utc), Mail, demo: true);

        Assert.StartsWith("MultiRent renewal due, no card for Nexora", subject, StringComparison.Ordinal);
        Assert.Contains("is due (€68.00), but there is no card we can charge", body, StringComparison.Ordinal);
        Assert.Contains("before 19 Dec 2026", body, StringComparison.Ordinal);
        Assert.Contains("para datës 19.12.2026", body, StringComparison.Ordinal);
        Assert.Contains("Add a card: https://admin.example.test/admin/billing", body, StringComparison.Ordinal);
        Assert.Contains("Demo billing", body, StringComparison.Ordinal);
    }

    [Fact]
    public void A_failed_send_is_tried_again_four_times_then_given_up()
    {
        Assert.Equal(5, EmailRetry.MaxAttempts);
        Assert.Equal(TimeSpan.FromMinutes(1), EmailRetry.After(1));
        Assert.Equal(TimeSpan.FromHours(2), EmailRetry.After(4));
        Assert.Null(EmailRetry.After(5));
        Assert.Null(EmailRetry.After(0));
    }

    [Fact]
    public void A_stored_error_is_one_short_line()
    {
        var error = EmailRetry.Describe(new InvalidOperationException("line one\r\nline two" + new string('x', 600)));
        Assert.StartsWith("InvalidOperationException: line one line two", error, StringComparison.Ordinal);
        Assert.Equal(500, error.Length);
    }

    // How PdfDocument writes text: WinAnsi bytes (so € is 0x80), read back here as Latin-1.
    private static string Encode(string text) => Latin1.GetString(PdfDocument.Encode(text));
}
