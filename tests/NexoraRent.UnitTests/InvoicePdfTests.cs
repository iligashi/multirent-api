using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using NexoraRent.Core.Documents;

namespace NexoraRent.UnitTests;

public partial class InvoicePdfTests
{
    private static readonly Encoding Latin1 = Encoding.Latin1;

    [Fact]
    public void The_file_is_a_well_formed_pdf_whose_cross_reference_points_at_each_object()
    {
        var pdf = Latin1.GetString(InvoicePdf.Render(Invoice()));

        Assert.StartsWith("%PDF-1.3\n", pdf, StringComparison.Ordinal);
        Assert.EndsWith("%%EOF\n", pdf, StringComparison.Ordinal);

        var startXref = int.Parse(StartXrefPattern().Match(pdf).Groups[1].Value, CultureInfo.InvariantCulture);
        Assert.StartsWith("xref\n", pdf[startXref..], StringComparison.Ordinal);
        var offsets = OffsetPattern().Matches(pdf[startXref..]).Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).ToList();
        Assert.Equal(6, offsets.Count); // catalog, pages, two fonts, one page and its content
        for (var i = 0; i < offsets.Count; i++)
        {
            Assert.StartsWith($"{i + 1} 0 obj", pdf[offsets[i]..], StringComparison.Ordinal);
        }

        var length = int.Parse(LengthPattern().Match(pdf).Groups[1].Value, CultureInfo.InvariantCulture);
        var stream = pdf.IndexOf("stream\n", StringComparison.Ordinal) + "stream\n".Length;
        Assert.Equal("\nendstream", pdf.Substring(stream + length, "\nendstream".Length));
    }

    [Fact]
    public void The_invoice_prints_the_booking_like_express()
    {
        var pdf = Latin1.GetString(InvoicePdf.Render(Invoice()));

        foreach (var text in new[]
        {
            "(Parity Rentals) Tj", "(INVOICE) Tj", "(#DRC-20340910-123456) Tj", "(Date: 01/09/2034) Tj",
            "(Arta Krasniqi) Tj", "(CONFIRMED) Tj", "(10 Sept 2034) Tj", "(13 Sept 2034) Tj", "(3 days) Tj",
            "(Skoda Octavia \\(2022\\)) Tj", "(sedan) Tj", "(-) Tj", "(Pickup: Drenas - Main Street 1) Tj", "(Return: Airport) Tj",
            "(Car Rental - Skoda Octavia) Tj", "(€45.00) Tj", "(€135.00) Tj", "(GPS Navigation) Tj", "(€5.00/day) Tj",
            "(€30.00) Tj", "(-€10.00) Tj", "(€155.00) Tj", "(Thank you for choosing Parity Rentals!) Tj",
            "(Drenas, Kosovo | +383 44 000 000 | ) Tj",
        })
        {
            Assert.Contains(Latin1.GetString(PdfDocument.Encode(text)), pdf, StringComparison.Ordinal);
        }

        // No email setting: the header leaves it empty, as Express does.
        Assert.Contains("(Phone: +383 44 000 000 | Email: ) Tj", pdf, StringComparison.Ordinal);
    }

    [Fact]
    public void Right_aligned_text_ends_at_the_margin()
    {
        var doc = new PdfDocument();
        doc.Text("INVOICE", 400, 50, PdfFonts.HelveticaBold, 28, PdfColor.Hex("#1a1a2e"), TextAlign.Right);
        var pdf = Latin1.GetString(doc.ToBytes());

        var x = double.Parse(TextPositionPattern().Match(pdf).Groups[1].Value, CultureInfo.InvariantCulture);
        Assert.Equal(PdfDocument.PageWidth - PdfDocument.Margin, x + PdfDocument.Measure("INVOICE", PdfFonts.HelveticaBold, 28), 2);
    }

    [Fact]
    public void Widths_come_from_the_afm_metrics()
    {
        // H 722, e 556, l 222, l 222, o 556 in Helvetica; € is 556 in both fonts.
        Assert.Equal(22.78, PdfDocument.Measure("Hello", PdfFonts.Helvetica, 10), 3);
        Assert.Equal(5.56, PdfDocument.Measure("€", PdfFonts.HelveticaBold, 10), 3);
        Assert.Equal(11.56, PdfFonts.Helvetica.LineHeight(10), 3);
    }

    [Fact]
    public void Text_is_encoded_as_win_ansi_and_the_rest_becomes_a_question_mark()
    {
        Assert.Equal([0x80, 0xEB, 0xE7, 0x93, (byte)'?', (byte)'?', (byte)' '], PdfDocument.Encode("€ëç“ć\U0001F600\t"));
    }

    [Fact]
    public void Long_text_wraps_within_its_width()
    {
        var doc = new PdfDocument();
        var below = doc.Text("one two three four", 50, 100, PdfFonts.Helvetica, 10, PdfColor.Hex("#000000"), width: 40);

        var pdf = Latin1.GetString(doc.ToBytes());
        Assert.Contains("(one two) Tj", pdf, StringComparison.Ordinal);
        Assert.Contains("(three) Tj", pdf, StringComparison.Ordinal);
        Assert.Contains("(four) Tj", pdf, StringComparison.Ordinal);
        Assert.Equal(100 + (3 * PdfFonts.Helvetica.LineHeight(10)), below, 3);
    }

    [Fact]
    public void Many_extras_continue_on_a_second_page()
    {
        var extras = Enumerable.Range(1, 20).Select(i => new InvoiceExtra { Name = $"Extra {i:00}", Quantity = 1, Price = 3.00m }).ToList();
        var pdf = Latin1.GetString(InvoicePdf.Render(Invoice() with { Extras = extras }));

        Assert.Contains("/Count 2", pdf, StringComparison.Ordinal);
        Assert.Contains("(Extra 20) Tj", pdf, StringComparison.Ordinal);
        Assert.Equal(2, Regex.Count(pdf, @"\(DESCRIPTION\) Tj"));
    }

    [Theory]
    [InlineData("\"Nexora\"", "Nexora")]
    [InlineData("\"\"", null)]
    [InlineData("false", null)]
    [InlineData("0", null)]
    [InlineData("null", null)]
    [InlineData("12.5", "12.5")]
    [InlineData("[\"a\",null,1]", "a,,1")]
    [InlineData("{\"x\":1}", "[object Object]")]
    [InlineData("not json", "not json")]
    public void Settings_print_as_javascript_would(string stored, string? expected) =>
        Assert.Equal(expected, InvoicePdf.Setting(new Dictionary<string, string> { ["company_name"] = stored }, "company_name"));

    [Theory]
    [InlineData(10d / 3, "3.33")]
    [InlineData(1.005, "1.00")]
    [InlineData(0.125, "0.13")]
    [InlineData(105.30000000000001, "105.30")]
    [InlineData(2.675, "2.67")]
    [InlineData(0.005, "0.01")]
    [InlineData(123456789.125, "123456789.13")]
    [InlineData(0d, "0.00")]
    public void Money_is_formatted_like_to_fixed(double value, string expected) => Assert.Equal(expected, InvoicePdf.Fixed(value));

    [Fact]
    public void Dates_and_file_names_match_express()
    {
        Assert.Equal("05 Sept 2034", InvoicePdf.LongDate(new DateTime(2034, 9, 5, 10, 0, 0)));
        Assert.Equal("01 Jun 2034", InvoicePdf.LongDate(new DateTime(2034, 6, 1)));
        Assert.Equal("05/09/2034", InvoicePdf.ShortDate(new DateTime(2034, 9, 5)));
        Assert.Equal("invoice-DRC-1.pdf", InvoicePdf.FileName("DRC-1"));
        Assert.Equal("invoice-a_b__c.pdf", InvoicePdf.FileName("a\"b\r\nc"));
    }

    private static InvoiceData Invoice() => new()
    {
        ReservationNo = "DRC-20340910-123456",
        CreatedAt = new DateTime(2034, 9, 1, 12, 0, 0),
        Status = "confirmed",
        PickupDate = new DateTime(2034, 9, 10, 10, 0, 0),
        DropoffDate = new DateTime(2034, 9, 13, 10, 0, 0),
        TotalDays = 3,
        DailyRate = 45.00m,
        ExtrasTotal = 30.00m,
        Discount = 10.00m,
        TotalPrice = 155.00m,
        Brand = "Skoda",
        Model = "Octavia",
        Year = 2022,
        Category = "sedan",
        PickupLocationName = "Drenas",
        PickupAddress = "Main Street 1",
        DropoffLocationName = "Airport",
        CustomerName = "Arta Krasniqi",
        Extras = [new InvoiceExtra { Name = "GPS Navigation", Quantity = 2, Price = 30.00m }],
        Settings = new Dictionary<string, string>
        {
            ["company_name"] = "\"Parity Rentals\"",
            ["company_phone"] = "\"+383 44 000 000\"",
            ["company_email"] = "\"\"",
        },
    };

    [GeneratedRegex(@"startxref\n(\d+)\n")]
    private static partial Regex StartXrefPattern();

    [GeneratedRegex(@"(\d{10}) 00000 n ")]
    private static partial Regex OffsetPattern();

    [GeneratedRegex(@"/Length (\d+)")]
    private static partial Regex LengthPattern();

    [GeneratedRegex(@"Tf [\d. ]+? rg ([\d.]+) [\d.]+ Td")]
    private static partial Regex TextPositionPattern();
}
