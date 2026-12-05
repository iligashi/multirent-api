using System.Globalization;
using NexoraRent.Core.Billing;

namespace NexoraRent.Core.Documents;

/// <summary>
/// The PDF of a MultiRent subscription invoice (ADR 22): who bills, the company billed, the period,
/// the base fee and the fee per active branch, and whether it was paid. A declined charge prints
/// that nothing was collected; a demo charge prints that no real money moved.
/// </summary>
public static class BillingInvoicePdf
{
    private const double Left = 50;
    private const double Right = 545;
    private const double FooterY = 760;

    private static readonly PdfColor Accent = PdfColor.Hex("#2563eb");
    private static readonly PdfColor Dark = PdfColor.Hex("#0f172a");
    private static readonly PdfColor Gray = PdfColor.Hex("#64748b");
    private static readonly PdfColor Text = PdfColor.Hex("#334155");
    private static readonly PdfColor LightGray = PdfColor.Hex("#f1f5f9");
    private static readonly PdfColor Rule = PdfColor.Hex("#e2e8f0");
    private static readonly PdfColor White = PdfColor.Hex("#ffffff");
    private static readonly PdfColor Green = PdfColor.Hex("#047857");
    private static readonly PdfColor Red = PdfColor.Hex("#b91c1c");
    private static readonly PdfColor Amber = PdfColor.Hex("#b45309");

    private static readonly string[] Months = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];

    private static PdfFont Regular => PdfFonts.Helvetica;

    private static PdfFont Bold => PdfFonts.HelveticaBold;

    /// <summary><c>MR-000001.pdf</c>; anything but letters, digits, <c>-</c> and <c>_</c> becomes <c>_</c>, so it is a safe header value.</summary>
    public static string FileName(string number)
    {
        ArgumentNullException.ThrowIfNull(number);
        return string.Concat(number.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_')) + ".pdf";
    }

    public static byte[] Render(BillingInvoiceDocument document, BillingSeller seller)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(seller);
        var invoice = document.Invoice;
        var paid = invoice.Status == "paid";
        var doc = new PdfDocument();

        // Who bills
        doc.Text(seller.Name, Left, 50, Bold, 22, Accent, width: 300);
        double sellerY = 78;
        foreach (var line in new[] { seller.Address, seller.Email }.Where(line => !string.IsNullOrWhiteSpace(line)))
        {
            sellerY = doc.Text(line!, Left, sellerY, Regular, 9, Gray, width: 300);
        }

        // The invoice
        doc.Text("INVOICE", 345, 50, Bold, 26, Dark, TextAlign.Right, 200);
        doc.Text(invoice.Number, 345, 84, Regular, 10, Gray, TextAlign.Right, 200);
        doc.Text($"Issued {Date(invoice.CreatedAt)}", 345, 98, Regular, 10, Gray, TextAlign.Right, 200);

        var y = Math.Max(sellerY, 116) + 8;
        doc.Line(Left, y, Right, y, Accent, 2);
        y += 20;

        // The company billed, and the period
        double billY = doc.Text("Billed to", Left, y, Bold, 11, Dark) + 4;
        billY = doc.Text(document.LegalName ?? document.CompanyName, Left, billY, Regular, 10, Text, width: 230);
        if (document.LegalName is not null && !string.Equals(document.LegalName, document.CompanyName, StringComparison.Ordinal))
        {
            billY = doc.Text($"Trading as {document.CompanyName}", Left, billY, Regular, 10, Text, width: 230);
        }

        if (!string.IsNullOrWhiteSpace(document.TaxNumber))
        {
            billY = doc.Text($"Tax number: {document.TaxNumber}", Left, billY, Regular, 10, Text, width: 230);
        }

        if (!string.IsNullOrWhiteSpace(document.Address))
        {
            billY = doc.Text(document.Address, Left, billY, Regular, 10, Text, width: 230);
        }

        const double detailX = 310;
        const double valueX = 395;
        doc.Text("Subscription", detailX, y, Bold, 11, Dark);
        doc.Text("Period:", detailX, y + 19, Regular, 10, Text);
        doc.Text($"{Date(invoice.PeriodStart)} to {Date(invoice.PeriodEnd)}", valueX, y + 19, Regular, 10, Text, width: 150);
        doc.Text("Active branches:", detailX, y + 37, Regular, 10, Text);
        doc.Text(Number(invoice.BranchCount), valueX, y + 37, Regular, 10, Text);
        doc.Text("Status:", detailX, y + 55, Regular, 10, Text);
        doc.Text(paid ? "PAID" : "PAYMENT FAILED", valueX, y + 55, Bold, 10, paid ? Green : Red);

        y = Math.Max(billY, y + 75) + 20;

        // The charge
        doc.Rectangle(Left, y, Right - Left, 24, Dark);
        doc.Text("DESCRIPTION", 60, y + 7, Bold, 9, White);
        doc.Text("QTY", 330, y + 7, Bold, 9, White);
        doc.Text("UNIT PRICE", 390, y + 7, Bold, 9, White);
        doc.Text("AMOUNT", 475, y + 7, Bold, 9, White);
        y += 24;

        y = Row(doc, y, LightGray, "Monthly base fee", 1, invoice.BasePriceCents, invoice.Currency);
        y = Row(doc, y, White, "Active branches", invoice.BranchCount, invoice.BranchPriceCents, invoice.Currency);

        y += 12;
        doc.Line(350, y, Right, y, Accent, 1.5);
        y += 10;
        doc.Text("TOTAL", 350, y, Bold, 14, Accent);
        doc.Text(BillingMoney.Format(invoice.TotalCents, invoice.Currency), 425, y, Bold, 14, Accent, TextAlign.Right, 120);
        y += 36;

        if (!paid)
        {
            var reason = string.IsNullOrWhiteSpace(invoice.FailureReason) ? "The card was declined" : invoice.FailureReason.Trim().TrimEnd('.');
            y = doc.Text($"This charge failed: {reason}. Nothing was collected; the amount is still due.", Left, y, Bold, 10, Red) + 8;
        }

        if (document.IsDemo)
        {
            doc.Text("Demo billing: this invoice was made with a test card. No real money was charged.", Left, y, Regular, 10, Amber);
        }

        // Footer
        doc.Line(Left, FooterY, Right, FooterY, Rule, 0.5);
        doc.Text($"Thank you for using {seller.Name}.", Left, FooterY + 10, Regular, 8, Gray, TextAlign.Center, Right - Left);
        return doc.ToBytes();
    }

    /// <summary><c>05 Dec 2026</c>, the date of a UTC time.</summary>
    public static string Date(DateTime value) =>
        string.Create(CultureInfo.InvariantCulture, $"{value.Day:00} {Months[value.Month - 1]} {value.Year}");

    private static double Row(PdfDocument doc, double y, PdfColor background, string description, int quantity, int unitCents, string currency)
    {
        doc.Rectangle(Left, y, Right - Left, 26, background);
        doc.Text(description, 60, y + 8, Regular, 9, Dark);
        doc.Text(Number(quantity), 330, y + 8, Regular, 9, Dark);
        doc.Text(BillingMoney.Format(unitCents, currency), 390, y + 8, Regular, 9, Dark);
        doc.Text(BillingMoney.Format((long)unitCents * quantity, currency), 475, y + 8, Bold, 9, Dark);
        return y + 26;
    }

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);
}
