using System.Globalization;
using System.Text;

namespace NexoraRent.Core.Documents;

public enum TextAlign
{
    Left,
    Center,
    Right,
}

/// <summary>An RGB colour from a <c>#rrggbb</c> code, as pdfkit's <c>fillColor</c> takes it.</summary>
public readonly record struct PdfColor(byte R, byte G, byte B)
{
    public static PdfColor Hex(string hex)
    {
        ArgumentNullException.ThrowIfNull(hex);
        if (hex.Length != 7 || hex[0] != '#' || !int.TryParse(hex.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value))
        {
            throw new ArgumentException($"Not a #rrggbb colour: {hex}", nameof(hex));
        }

        return new PdfColor((byte)(value >> 16), (byte)(value >> 8), (byte)value);
    }
}

/// <summary>
/// A small PDF 1.3 writer for one-off documents: A4 pages with text in the standard Helvetica
/// fonts, filled rectangles and lines. Coordinates are pdfkit's: points from the top-left
/// corner, and a text's <c>y</c> is the top of its first line. Text is WinAnsi; characters
/// outside it print as <c>?</c>. Content is not compressed, so it stays small and readable.
/// </summary>
public sealed class PdfDocument
{
    public const double PageWidth = 595.28;
    public const double PageHeight = 841.89;
    public const double Margin = 50;

    private static readonly IReadOnlyList<PdfFont> Fonts = [PdfFonts.Helvetica, PdfFonts.HelveticaBold];

    private readonly List<MemoryStream> _pages = [];

    public PdfDocument() => AddPage();

    private MemoryStream Page => _pages[^1];

    public void AddPage() => _pages.Add(new MemoryStream());

    /// <summary>
    /// pdfkit's <c>text(text, x, y, { align })</c>: wraps at spaces (or inside a word too long for a
    /// line) within <paramref name="width"/>, which defaults to the space left before the right
    /// margin. Returns the <c>y</c> below the last line.
    /// </summary>
    public double Text(string text, double x, double y, PdfFont font, double size, PdfColor color, TextAlign align = TextAlign.Left, double? width = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(font);
        var lineWidth = width ?? (PageWidth - Margin - x);
        var fontIndex = IndexOf(font);

        foreach (var line in Wrap(Encode(text), font, size, lineWidth))
        {
            var offset = align switch
            {
                TextAlign.Right => lineWidth - Measure(line, font, size),
                TextAlign.Center => (lineWidth - Measure(line, font, size)) / 2,
                _ => 0,
            };

            var baseline = PageHeight - (y + (font.Ascender / 1000d * size));
            Write($"BT /F{fontIndex + 1} {Number(size)} Tf {Fill(color)} {Number(x + offset)} {Number(baseline)} Td (");
            WriteEscaped(line);
            Write(") Tj ET\n");
            y += font.LineHeight(size);
        }

        return y;
    }

    public void Rectangle(double x, double y, double width, double height, PdfColor color) =>
        Write($"{Fill(color)} {Number(x)} {Number(PageHeight - y - height)} {Number(width)} {Number(height)} re f\n");

    public void Line(double x1, double y1, double x2, double y2, PdfColor color, double lineWidth) =>
        Write($"{Number(color.R / 255d)} {Number(color.G / 255d)} {Number(color.B / 255d)} RG {Number(lineWidth)} w {Number(x1)} {Number(PageHeight - y1)} m {Number(x2)} {Number(PageHeight - y2)} l S\n");

    /// <summary>The width of <paramref name="text"/> in points, as it would print.</summary>
    public static double Measure(string text, PdfFont font, double size)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Measure(Encode(text), font, size);
    }

    /// <summary>
    /// The text as WinAnsi bytes, like pdfkit's <c>encodeText</c>: Latin-1 as is, the typographic
    /// characters of 0x80–0x9F (€, quotes, dashes) mapped, anything else <c>?</c>.
    /// Line breaks are kept for <see cref="Wrap"/>; other control characters become spaces.
    /// </summary>
    public static byte[] Encode(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var bytes = new List<byte>(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            var value = rune.Value;
            bytes.Add(value switch
            {
                '\n' => (byte)'\n',
                '\r' => (byte)' ',
                < 32 => (byte)' ',
                < 127 => (byte)value,
                >= 0xA0 and <= 0xFF => (byte)value,
                _ => WinAnsiExtras.TryGetValue(value, out var code) ? code : (byte)'?',
            });
        }

        return [.. bytes];
    }

    public byte[] ToBytes()
    {
        using var output = new MemoryStream();
        var offsets = new List<long>();

        // 1 catalog, 2 page tree, 3–4 fonts, then a page and its content for each page.
        var pageIds = Enumerable.Range(0, _pages.Count).Select(i => 5 + (i * 2)).ToList();
        AddObject("<< /Type /Catalog /Pages 2 0 R >>");
        AddObject($"<< /Type /Pages /Kids [{string.Join(' ', pageIds.Select(id => $"{id} 0 R"))}] /Count {_pages.Count} >>");
        foreach (var font in Fonts)
        {
            AddObject($"<< /Type /Font /Subtype /Type1 /BaseFont /{font.Name} /Encoding /WinAnsiEncoding >>");
        }

        for (var i = 0; i < _pages.Count; i++)
        {
            AddObject(
                $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {Number(PageWidth)} {Number(PageHeight)}] " +
                $"/Resources << /Font << /F1 3 0 R /F2 4 0 R >> >> /Contents {pageIds[i] + 1} 0 R >>");
            var content = _pages[i].ToArray();
            AddObject($"<< /Length {content.Length} >>\nstream\n", content, "\nendstream");
        }

        var xref = output.Position;
        Ascii(output, $"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets)
        {
            Ascii(output, $"{offset.ToString("D10", CultureInfo.InvariantCulture)} 00000 n \n");
        }

        Ascii(output, $"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return output.ToArray();

        void AddObject(string body, byte[]? stream = null, string? after = null)
        {
            if (offsets.Count == 0)
            {
                // The binary comment tells tools the file is not plain text.
                Ascii(output, "%PDF-1.3\n");
                output.Write([(byte)'%', 0xE2, 0xE3, 0xCF, 0xD3, (byte)'\n']);
            }

            offsets.Add(output.Position);
            Ascii(output, $"{offsets.Count} 0 obj\n{body}");
            if (stream is not null)
            {
                output.Write(stream);
                Ascii(output, after!);
            }

            Ascii(output, "\nendobj\n");
        }
    }

    private static readonly Dictionary<int, byte> WinAnsiExtras = new()
    {
        [0x20AC] = 0x80, [0x201A] = 0x82, [0x0192] = 0x83, [0x201E] = 0x84, [0x2026] = 0x85, [0x2020] = 0x86,
        [0x2021] = 0x87, [0x02C6] = 0x88, [0x2030] = 0x89, [0x0160] = 0x8A, [0x2039] = 0x8B, [0x0152] = 0x8C,
        [0x017D] = 0x8E, [0x2018] = 0x91, [0x2019] = 0x92, [0x201C] = 0x93, [0x201D] = 0x94, [0x2022] = 0x95,
        [0x2013] = 0x96, [0x2014] = 0x97, [0x02DC] = 0x98, [0x2122] = 0x99, [0x0161] = 0x9A, [0x203A] = 0x9B,
        [0x0153] = 0x9C, [0x017E] = 0x9E, [0x0178] = 0x9F,
    };

    private static int IndexOf(PdfFont font)
    {
        for (var i = 0; i < Fonts.Count; i++)
        {
            if (ReferenceEquals(Fonts[i], font))
            {
                return i;
            }
        }

        throw new ArgumentException($"{font.Name} is not one of the document's fonts", nameof(font));
    }

    private static double Measure(ReadOnlySpan<byte> text, PdfFont font, double size)
    {
        var units = 0;
        foreach (var code in text)
        {
            units += font.Width(code);
        }

        return units / 1000d * size;
    }

    /// <summary>Greedy wrapping: words stay whole when they fit, and spaces at a break are dropped.</summary>
    private static List<byte[]> Wrap(byte[] text, PdfFont font, double size, double width)
    {
        var lines = new List<byte[]>();
        foreach (var paragraph in Split(text, (byte)'\n'))
        {
            var line = new List<byte>();
            foreach (var word in Split(paragraph, (byte)' '))
            {
                var candidate = line.Count == 0 ? word : [.. line, (byte)' ', .. word];
                if (Measure(candidate, font, size) <= width || (line.Count == 0 && word.Length == 0))
                {
                    line = [.. candidate];
                    continue;
                }

                if (line.Count > 0)
                {
                    lines.Add([.. line]);
                    line = [];
                }

                // A word wider than the line is broken between characters.
                foreach (var code in word)
                {
                    if (line.Count > 0 && Measure([.. line, code], font, size) > width)
                    {
                        lines.Add([.. line]);
                        line = [];
                    }

                    line.Add(code);
                }
            }

            lines.Add([.. line]);
        }

        return lines;
    }

    private static IEnumerable<byte[]> Split(byte[] text, byte separator)
    {
        var start = 0;
        for (var i = 0; i <= text.Length; i++)
        {
            if (i == text.Length || text[i] == separator)
            {
                yield return text[start..i];
                start = i + 1;
            }
        }
    }

    private void WriteEscaped(byte[] text)
    {
        foreach (var code in text)
        {
            if (code is (byte)'(' or (byte)')' or (byte)'\\')
            {
                Page.WriteByte((byte)'\\');
            }

            Page.WriteByte(code);
        }
    }

    private void Write(string ascii) => Ascii(Page, ascii);

    private static void Ascii(Stream stream, string text) => stream.Write(Encoding.ASCII.GetBytes(text));

    private static string Fill(PdfColor color) =>
        $"{Number(color.R / 255d)} {Number(color.G / 255d)} {Number(color.B / 255d)} rg";

    private static string Number(double value) => Math.Round(value, 3).ToString("0.###", CultureInfo.InvariantCulture);
}
