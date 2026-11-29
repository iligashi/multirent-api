using NetVips;
using NexoraRent.Core.Uploads;
using NexoraRent.Infrastructure.Uploads;

namespace NexoraRent.UnitTests;

/// <summary>Runs the real libvips (NetVips.Native) on images made here.</summary>
public class ImageOptimizerTests
{
    private static readonly VipsImageOptimizer Optimizer = new();

    [Fact]
    public void A_large_png_becomes_a_webp_that_fits_1600()
    {
        var png = Encode(Image.Black(3200, 2000).Linear([1], [128]).Cast(Enums.BandFormat.Uchar).Bandjoin([64, 32]), ".png");

        var (width, height, loader) = Decode(Optimize(png));

        Assert.Equal((1600, 1000, "webpload_buffer"), (width, height, loader));
    }

    [Fact]
    public void A_small_image_is_not_enlarged()
    {
        var (width, height, _) = Decode(Optimize(Encode(Colour(400, 300), ".webp")));

        Assert.Equal((400, 300), (width, height));
    }

    [Fact]
    public void A_jpeg_is_turned_upright_and_its_exif_with_gps_is_dropped()
    {
        using var photo = Colour(800, 400).Mutate(image =>
        {
            image.Set(GValue.GIntType, "orientation", 6); // rotate 90° clockwise to show
            image.Set(GValue.GStrType, "exif-ifd3-GPSLatitude", "42/1 39/1 0/1");
        });
        var jpeg = photo.JpegsaveBuffer(keep: Enums.ForeignKeep.All);
        Assert.Contains("orientation", Image.NewFromBuffer(jpeg).GetFields());

        var webp = Optimize(jpeg);

        using var result = Image.NewFromBuffer(webp);
        Assert.Equal((400, 800), (result.Width, result.Height));
        Assert.DoesNotContain(result.GetFields(), field => field.StartsWith("exif", StringComparison.Ordinal) || field == "orientation");
    }

    [Fact]
    public void Avif_is_accepted()
    {
        var avif = Colour(640, 480).HeifsaveBuffer(compression: Enums.ForeignHeifCompression.Av1);

        var (width, height, _) = Decode(Optimize(avif));

        Assert.Equal((640, 480), (width, height));
    }

    [Fact]
    public void Other_formats_and_broken_files_are_refused()
    {
        var gif = Colour(64, 64).GifsaveBuffer();
        Assert.Equal(ImageUploadRules.InvalidImageMessage, Optimizer.Optimize(gif).Error); // its loader is blocked

        Assert.Equal(ImageUploadRules.InvalidImageMessage, Optimizer.Optimize("not an image"u8.ToArray()).Error);

        var jpeg = Colour(200, 200).JpegsaveBuffer();
        Assert.Equal(ImageUploadRules.InvalidImageMessage, Optimizer.Optimize(jpeg[..(jpeg.Length / 2)]).Error);
    }

    [Fact]
    public void An_image_over_40_megapixels_is_refused_before_it_is_decoded()
    {
        var huge = Image.Black(8000, 5001).PngsaveBuffer(compression: 9);

        Assert.Equal(ImageUploadRules.InvalidImageMessage, Optimizer.Optimize(huge).Error);
    }

    private static byte[] Optimize(byte[] file)
    {
        var result = Optimizer.Optimize(file);
        Assert.True(result.Webp is not null, result.Error);
        return result.Webp;
    }

    private static (int Width, int Height, string Loader) Decode(byte[] file)
    {
        using var image = Image.NewFromBuffer(file);
        return (image.Width, image.Height, (string)image.Get("vips-loader"));
    }

    private static Image Colour(int width, int height) =>
        Image.Black(width, height).Linear([1], [200]).Cast(Enums.BandFormat.Uchar).Bandjoin([100, 50]).Copy(interpretation: Enums.Interpretation.Srgb);

    private static byte[] Encode(Image image, string format) => image.WriteToBuffer(format);
}
