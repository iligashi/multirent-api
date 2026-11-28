using System.Globalization;
using System.Numerics;
using System.Text.Json;

namespace NexoraRent.Core.Documents;

/// <summary>What the invoice of <c>GET /admin/reservations/:id/invoice</c> prints about the booking.</summary>
public sealed record InvoiceData
{
    public required string ReservationNo { get; init; }
    public DateTime? CreatedAt { get; init; }
    public required string Status { get; init; }
    public DateTime PickupDate { get; init; }
    public DateTime DropoffDate { get; init; }
    public int TotalDays { get; init; }
    public decimal DailyRate { get; init; }
    public decimal? ExtrasTotal { get; init; }
    public decimal? Discount { get; init; }
    public decimal TotalPrice { get; init; }
    public required string Brand { get; init; }
    public required string Model { get; init; }
    public int? Year { get; init; }
    public string? Color { get; init; }
    public string? LicensePlate { get; init; }
    public string? Category { get; init; }
    public string? PickupLocationName { get; init; }
    public string? PickupAddress { get; init; }
    public string? DropoffLocationName { get; init; }
    public string? DropoffAddress { get; init; }
    public string? CustomerName { get; init; }
    public string? CustomerEmail { get; init; }
    public string? CustomerPhone { get; init; }
    public IReadOnlyList<InvoiceExtra> Extras { get; init; } = [];

    /// <summary>The <c>settings</c> rows as stored (JSON text), by key.</summary>
    public IReadOnlyDictionary<string, string> Settings { get; init; } = new Dictionary<string, string>();
}

/// <summary>A booked extra. Settable properties, so Dapper converts MySQL's integer types itself.</summary>
public sealed record InvoiceExtra
{
    public required string Name { get; init; }
    public int? Quantity { get; init; }
    public decimal Price { get; init; }
}

/// <summary>
/// The pdfkit invoice of <c>admin.routes.js</c>, drawn at the same positions with the same fonts,
/// sizes and colours. Unlike pdfkit, rows that would run past the footer continue on a new page.
/// </summary>
public static class InvoicePdf
{
    private const string DefaultCompanyName = "Nexora Rent a Car";
    private const string DefaultCompanyAddress = "Drenas, Kosovo";

    // The footer line; pricing rows and totals that would reach it go to the next page.
    private const double FooterY = 760;

    private static readonly PdfColor Accent = PdfColor.Hex("#FF4D30");
    private static readonly PdfColor Dark = PdfColor.Hex("#1a1a2e");
    private static readonly PdfColor Gray = PdfColor.Hex("#666666");
    private static readonly PdfColor LightGray = PdfColor.Hex("#f5f5f5");
    private static readonly PdfColor Text = PdfColor.Hex("#333333");
    private static readonly PdfColor Rule = PdfColor.Hex("#e0e0e0");
    private static readonly PdfColor White = PdfColor.Hex("#ffffff");
    private static readonly PdfColor Green = PdfColor.Hex("#22c55e");

    // en-GB short months; ICU spells September "Sept".
    private static readonly string[] Months = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sept", "Oct", "Nov", "Dec"];

    private static PdfFont Regular => PdfFonts.Helvetica;

    private static PdfFont Bold => PdfFonts.HelveticaBold;

    /// <summary>
    /// <c>invoice-{reservation_no}.pdf</c>, the name Express sends. Characters other than letters,
    /// digits, <c>-</c>, <c>_</c> and <c>.</c> become <c>_</c>, so the name is always a safe header value.
    /// </summary>
    public static string FileName(string reservationNo)
    {
        ArgumentNullException.ThrowIfNull(reservationNo);
        var safe = string.Concat(reservationNo.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_'));
        return $"invoice-{safe}.pdf";
    }

    public static byte[] Render(InvoiceData r)
    {
        ArgumentNullException.ThrowIfNull(r);
        var doc = new PdfDocument();
        var company = Setting(r.Settings, "company_name") ?? DefaultCompanyName;
        var address = Setting(r.Settings, "company_address") ?? DefaultCompanyAddress;
        var phone = Setting(r.Settings, "company_phone") ?? string.Empty;
        var email = Setting(r.Settings, "company_email") ?? string.Empty;

        // Header
        doc.Text(company, 50, 50, Bold, 24, Accent);
        doc.Text(address, 50, 80, Regular, 9, Gray);
        doc.Text($"Phone: {phone} | Email: {email}", 50, 93, Regular, 9, Gray);

        // Invoice title
        doc.Text("INVOICE", 400, 50, Bold, 28, Dark, TextAlign.Right);
        doc.Text($"#{r.ReservationNo}", 400, 85, Regular, 10, Gray, TextAlign.Right);
        doc.Text($"Date: {ShortDate(r.CreatedAt ?? DateTime.UnixEpoch)}", 400, 100, Regular, 10, Gray, TextAlign.Right);

        doc.Line(50, 120, 545, 120, Accent, 2);

        // Customer
        double y = 140;
        doc.Text("Bill To:", 50, y, Bold, 11, Dark);
        y += 18;
        doc.Text(Or(r.CustomerName, "N/A"), 50, y, Regular, 10, Text);
        y += 15;
        if (!string.IsNullOrEmpty(r.CustomerEmail))
        {
            doc.Text(r.CustomerEmail, 50, y, Regular, 10, Text);
            y += 15;
        }

        if (!string.IsNullOrEmpty(r.CustomerPhone))
        {
            doc.Text(r.CustomerPhone, 50, y, Regular, 10, Text);
            y += 15;
        }

        // Reservation details
        const double boxY = 140;
        const double detailX = 300;
        const double valueX = 430;
        doc.Text("Reservation Details:", detailX, boxY, Bold, 11, Dark);
        doc.Text("Status:", detailX, boxY + 18, Regular, 10, Text);
        doc.Text(r.Status.ToUpperInvariant(), valueX, boxY + 18, Bold, 10, Accent);
        doc.Text("Pickup:", detailX, boxY + 36, Regular, 10, Text);
        doc.Text(LongDate(r.PickupDate), valueX, boxY + 36, Regular, 10, Text);
        doc.Text("Return:", detailX, boxY + 54, Regular, 10, Text);
        doc.Text(LongDate(r.DropoffDate), valueX, boxY + 54, Regular, 10, Text);
        doc.Text("Duration:", detailX, boxY + 72, Regular, 10, Text);
        doc.Text(Days(r.TotalDays), valueX, boxY + 72, Regular, 10, Text);

        // Vehicle
        y = Math.Max(y, boxY + 105) + 10;
        doc.Line(50, y, 545, y, Rule, 0.5);
        y += 15;
        doc.Text("Vehicle", 50, y, Bold, 11, Dark);
        y += 20;

        doc.Rectangle(50, y, 495, 24, Dark);
        doc.Text("VEHICLE", 60, y + 7, Bold, 9, White);
        doc.Text("CATEGORY", 220, y + 7, Bold, 9, White);
        doc.Text("COLOR", 320, y + 7, Bold, 9, White);
        doc.Text("PLATE", 420, y + 7, Bold, 9, White);
        y += 24;

        doc.Rectangle(50, y, 495, 28, LightGray);
        doc.Text($"{r.Brand} {r.Model} ({Js(r.Year)})", 60, y + 8, Bold, 10, Dark);
        doc.Text(Js(r.Category), 220, y + 8, Regular, 10, Dark);
        doc.Text(Or(r.Color, "-"), 320, y + 8, Regular, 10, Dark);
        doc.Text(Or(r.LicensePlate, "-"), 420, y + 8, Regular, 10, Dark);
        y += 28;

        // Locations
        y += 15;
        doc.Text($"Pickup: {r.PickupLocationName}{(string.IsNullOrEmpty(r.PickupAddress) ? string.Empty : " - " + r.PickupAddress)}", 60, y, Regular, 9, Gray);
        y += 14;
        doc.Text($"Return: {r.DropoffLocationName}{(string.IsNullOrEmpty(r.DropoffAddress) ? string.Empty : " - " + r.DropoffAddress)}", 60, y, Regular, 9, Gray);
        y += 25;

        // Pricing
        doc.Line(50, y, 545, y, Rule, 0.5);
        y += 15;
        doc.Text("Pricing Breakdown", 50, y, Bold, 11, Dark);
        y += 20;
        y = PricingHeader(doc, y);

        var baseAmount = (double)r.DailyRate * r.TotalDays;
        doc.Rectangle(50, y, 495, 26, LightGray);
        doc.Text($"Car Rental - {r.Brand} {r.Model}", 60, y + 8, Regular, 9, Dark);
        doc.Text(Days(r.TotalDays), 320, y + 8, Regular, 9, Dark);
        doc.Text($"€{Fixed((double)r.DailyRate)}", 390, y + 8, Regular, 9, Dark);
        doc.Text($"€{Fixed(baseAmount)}", 470, y + 8, Bold, 9, Dark);
        y += 26;

        foreach (var extra in r.Extras)
        {
            if (y + 26 > FooterY)
            {
                doc.AddPage();
                y = PricingHeader(doc, PdfDocument.Margin);
            }

            var quantity = extra.Quantity ?? 1;
            doc.Rectangle(50, y, 495, 26, y % 2 == 0 ? White : LightGray);
            doc.Text(extra.Name, 60, y + 8, Regular, 9, Dark);
            doc.Text(quantity.ToString(CultureInfo.InvariantCulture), 320, y + 8, Regular, 9, Dark);
            doc.Text($"€{Fixed((double)extra.Price / quantity / r.TotalDays)}/day", 390, y + 8, Regular, 9, Dark);
            doc.Text($"€{Fixed((double)extra.Price)}", 470, y + 8, Bold, 9, Dark);
            y += 26;
        }

        // Totals: up to four lines and the total, kept together above the footer.
        if (y + 100 > FooterY)
        {
            doc.AddPage();
            y = PdfDocument.Margin;
        }

        y += 10;
        doc.Line(350, y, 545, y, Rule, 0.5);
        y += 10;
        doc.Text("Subtotal:", 350, y, Regular, 10, Gray);
        doc.Text($"€{Fixed(baseAmount)}", 470, y, Regular, 10, Gray);
        y += 18;

        var totalsColor = Gray;
        if ((r.ExtrasTotal ?? 0) > 0)
        {
            doc.Text("Extras:", 350, y, Regular, 10, totalsColor);
            doc.Text($"€{Fixed((double)r.ExtrasTotal!.Value)}", 470, y, Regular, 10, totalsColor);
            y += 18;
        }

        if ((r.Discount ?? 0) > 0)
        {
            totalsColor = Green;
            doc.Text("Discount:", 350, y, Regular, 10, totalsColor);
            doc.Text($"-€{Fixed((double)r.Discount!.Value)}", 470, y, Regular, 10, totalsColor);
            y += 18;
        }

        doc.Line(350, y, 545, y, Accent, 1.5);
        y += 10;
        doc.Text("TOTAL:", 350, y, Bold, 14, Accent);
        doc.Text($"€{Fixed((double)r.TotalPrice)}", 460, y, Bold, 14, Accent);

        // Footer
        doc.Line(50, FooterY, 545, FooterY, Rule, 0.5);
        doc.Text($"Thank you for choosing {company}!", 50, FooterY + 10, Regular, 8, Gray, TextAlign.Center);
        doc.Text($"{address} | {phone} | {email}", 50, FooterY + 22, Regular, 8, Gray, TextAlign.Center);

        return doc.ToBytes();
    }

    /// <summary>
    /// <c>settings[key] || default</c>: the stored JSON parsed (or the raw text when it is not JSON)
    /// and printed as JS would; empty text, <c>null</c>, <c>false</c> and <c>0</c> count as unset.
    /// </summary>
    public static string? Setting(IReadOnlyDictionary<string, string> settings, string key)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!settings.TryGetValue(key, out var stored))
        {
            return null;
        }

        string? text;
        try
        {
            using var document = JsonDocument.Parse(stored);
            text = JsString(document.RootElement, topLevel: true);
        }
        catch (JsonException)
        {
            text = stored;
        }

        return string.IsNullOrEmpty(text) ? null : text;
    }

    /// <summary>
    /// JS <c>Number.prototype.toFixed(2)</c>: the exact value of the double, rounded half up to
    /// cents (.NET's <c>"F2"</c> rounds an exact tie such as 0.125 to even).
    /// </summary>
    public static string Fixed(double value)
    {
        if (!double.IsFinite(value))
        {
            return double.IsNaN(value) ? "NaN" : (value > 0 ? "Infinity" : "-Infinity");
        }

        var negative = value < 0;
        var bits = BitConverter.DoubleToInt64Bits(Math.Abs(value));
        var exponent = (int)((bits >> 52) & 0x7FF);
        var mantissa = bits & 0xF_FFFF_FFFF_FFFF;
        if (exponent == 0)
        {
            exponent = 1; // subnormal
        }
        else
        {
            mantissa |= 1L << 52;
        }

        // value = mantissa * 2^shift exactly; cents = floor(value * 100 + 1/2).
        var shift = exponent - 1075;
        var scaled = new BigInteger(mantissa) * 100;
        var cents = shift >= 0
            ? scaled << shift
            : ((scaled << 1) + (BigInteger.One << -shift)) >> (1 - shift);

        var text = BigInteger.DivRem(cents, 100, out var remainder).ToString(CultureInfo.InvariantCulture)
            + "." + ((int)remainder).ToString("00", CultureInfo.InvariantCulture);
        return negative && cents != 0 ? "-" + text : text;
    }

    /// <summary><c>toLocaleDateString('en-GB')</c>: <c>dd/MM/yyyy</c>.</summary>
    public static string ShortDate(DateTime value) => value.ToString("dd'/'MM'/'yyyy", CultureInfo.InvariantCulture);

    /// <summary><c>toLocaleDateString('en-GB', { day: '2-digit', month: 'short', year: 'numeric' })</c>.</summary>
    public static string LongDate(DateTime value) =>
        string.Create(CultureInfo.InvariantCulture, $"{value.Day:00} {Months[value.Month - 1]} {value.Year}");

    private static double PricingHeader(PdfDocument doc, double y)
    {
        doc.Rectangle(50, y, 495, 24, Dark);
        doc.Text("DESCRIPTION", 60, y + 7, Bold, 9, White);
        doc.Text("QTY", 320, y + 7, Bold, 9, White);
        doc.Text("RATE", 390, y + 7, Bold, 9, White);
        doc.Text("AMOUNT", 470, y + 7, Bold, 9, White);
        return y + 24;
    }

    private static string Days(int days) => string.Create(CultureInfo.InvariantCulture, $"{days} day{(days > 1 ? "s" : string.Empty)}");

    private static string Or(string? value, string fallback) => string.IsNullOrEmpty(value) ? fallback : value;

    // JS template literals print a missing value as "null".
    private static string Js(string? value) => value ?? "null";

    private static string Js(int? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "null";

    /// <summary>JS <c>String(value)</c> of a parsed setting; at the top level a falsy value is null.</summary>
    private static string? JsString(JsonElement value, bool topLevel) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.TryGetDouble(out var number) && !(topLevel && number == 0) ? JsNumber.Format(number) : (topLevel ? null : "0"),
        JsonValueKind.True => "true",
        JsonValueKind.False => topLevel ? null : "false",
        JsonValueKind.Null => topLevel ? null : string.Empty,
        JsonValueKind.Array => string.Join(',', value.EnumerateArray().Select(item => JsString(item, topLevel: false))),
        _ => "[object Object]",
    };
}
