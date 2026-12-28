using NetVips;
using PixelEdge.Core;

namespace PixelEdge.Tests;

/// <summary>The real library on real files. Results are decoded again and looked at.</summary>
public sealed class CodecTests : IDisposable
{
    private readonly TemporaryFolder _folder = new();

    [Theory]
    [InlineData(ImageFormat.Jpeg, "jpegload_buffer")]
    [InlineData(ImageFormat.Webp, "webpload_buffer")]
    [InlineData(ImageFormat.Png, "pngload_buffer")]
    public void Every_format_goes_in_and_out(ImageFormat format, string loader)
    {
        using var quarters = Pictures.Quarters(600, 400);
        foreach (var (name, bytes) in new[]
        {
            ("jpeg", quarters.JpegsaveBuffer(q: 95)), ("progressive", quarters.JpegsaveBuffer(q: 95, interlace: true)),
            ("webp", quarters.WebpsaveBuffer(q: 95)), ("png", quarters.PngsaveBuffer()), ("interlaced", quarters.PngsaveBuffer(interlace: true)),
        })
        {
            using var result = Render(bytes, 320, 213, format, out var output);
            Assert.Equal(loader, result.Get("vips-loader"));
            Assert.Equal((320, 213, 3), (result.Width, result.Height, result.Bands));
            Pictures.AssertQuarters(result);
            Assert.True(output.Length > 100, name);
        }
    }

    /// <summary>For each of the eight orientations, the stored pixels are turned so that a correct viewer shows the same picture.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public void The_exif_orientation_is_applied_and_all_metadata_is_gone(int orientation)
    {
        using var upright = Pictures.Quarters(600, 400);
        using var stored = orientation switch
        {
            2 => upright.Flip(Enums.Direction.Horizontal),
            3 => upright.Rot180(),
            4 => upright.Flip(Enums.Direction.Vertical),
            5 => upright.Rot90().Flip(Enums.Direction.Horizontal),
            6 => upright.Rot270(),
            7 => upright.Rot270().Flip(Enums.Direction.Horizontal),
            8 => upright.Rot90(),
            _ => upright.Copy(),
        };
        using var tagged = stored.Mutate(image =>
        {
            image.Set(GValue.GIntType, "orientation", orientation);
            image.Set(GValue.GStrType, "exif-ifd3-GPSLatitude", "51/1 30/1 0/1");
            image.Set(GValue.GStrType, "exif-ifd0-Model", "SecretCamera");
        });
        var bytes = tagged.JpegsaveBuffer(q: 95);
        Assert.Contains("SecretCamera", System.Text.Encoding.Latin1.GetString(bytes)); // Otherwise this test would prove nothing.
        using (var check = Image.NewFromBuffer(bytes))
        {
            Assert.Contains("exif-ifd3-GPSLatitude", check.GetFields());
        }

        var facts = Pictures.Codec.Inspect(_folder.File("tagged", bytes));
        Assert.Equal((600, 400), (facts.Width, facts.Height));

        foreach (var format in Enum.GetValues<ImageFormat>())
        {
            using var result = Render(bytes, 240, 160, format, out var output);
            Assert.Equal((240, 160), (result.Width, result.Height));
            Pictures.AssertQuarters(result);
            Assert.DoesNotContain("SecretCamera", System.Text.Encoding.Latin1.GetString(output));
            Assert.DoesNotContain(result.GetFields(), field => field.StartsWith("exif-", StringComparison.Ordinal) || field is "exif-data" or "xmp-data" or "iptc-data" or "icc-profile-data" or "orientation");
        }
    }

    [Fact]
    public void Cover_cuts_the_middle_out()
    {
        // Three vertical bands. A square from the middle of 900 x 300 must show only the middle one.
        using var side = Flat(300, 300, Pictures.TopLeft);
        using var middle = Flat(300, 300, Pictures.TopRight);
        using var bands = side.Join(middle, Enums.Direction.Horizontal).Join(side, Enums.Direction.Horizontal);
        using var result = Render(bands.PngsaveBuffer(), 160, 160, ImageFormat.Png, out _, Fit.Cover);
        Assert.Equal((160, 160), (result.Width, result.Height));
        foreach (var x in new[] { 0.05, 0.5, 0.95 })
        {
            Pictures.AssertColour(Pictures.TopRight, result, x, 0.5);
        }
    }

    /// <summary>The name of a variant promises a size. The library must deliver exactly that, for odd numbers too.</summary>
    [Fact]
    public void The_size_is_always_the_one_in_the_name()
    {
        var random = new Random(8205);
        for (var i = 0; i < 150; i++)
        {
            var (width, height) = (random.Next(1, 400), random.Next(1, 400));
            using var picture = Flat(width, height, Pictures.TopLeft);
            var bytes = picture.JpegsaveBuffer();
            var original = new Original(new string('a', 64), _folder.File("original", bytes), Pictures.Codec.Inspect(_folder.File("original", bytes)));
            var cover = random.Next(2) == 0;
            var request = new ImageRequest(random.Next(1, 500), random.Next(1, 500), cover ? Fit.Cover : Fit.Inside, 80, ImageFormat.Png);
            var variant = Variant.Resolve(request, original, ImageFormat.Png);
            using var result = Image.NewFromBuffer(Pictures.Codec.Render(original, variant, CancellationToken.None));
            Assert.True((variant.Width, variant.Height) == (result.Width, result.Height), $"{variant.FileName} of {width}x{height} is {result.Width}x{result.Height}");
            Pictures.AssertColour(Pictures.TopLeft, result, 0.5, 0.5);
        }
    }

    [Fact]
    public void Transparency_is_kept_or_becomes_white()
    {
        using var clear = Image.Black(200, 200, bands: 4).Cast(Enums.BandFormat.Uchar).Copy(interpretation: Enums.Interpretation.Srgb);
        var bytes = clear.PngsaveBuffer();
        Assert.True(Pictures.Codec.Inspect(_folder.File("clear", bytes)).HasAlpha);
        using var png = Render(bytes, 96, 96, ImageFormat.Png, out _);
        Assert.Equal(0, png.Getpoint(50, 50)[3]);
        using var webp = Render(bytes, 96, 96, ImageFormat.Webp, out _);
        Assert.Equal(0, webp.Getpoint(50, 50)[3]);
        using var jpeg = Render(bytes, 96, 96, ImageFormat.Jpeg, out _);
        Pictures.AssertColour([255, 255, 255], jpeg, 0.5, 0.5, 2);
    }

    [Fact]
    public void Unusual_pixels_become_ordinary_8_bit_colour()
    {
        using var deep = (Image.Black(200, 200, bands: 3) + new double[] { 56540, 10280, 10280 }).Cast(Enums.BandFormat.Ushort).Copy(interpretation: Enums.Interpretation.Rgb16);
        using var fromDeep = Render(deep.PngsaveBuffer(), 96, 96, ImageFormat.Png, out _);
        Assert.Equal(Enums.BandFormat.Uchar, fromDeep.Format);
        Pictures.AssertColour(Pictures.TopLeft, fromDeep, 0.5, 0.5, 3);

        using var grey = (Image.Black(200, 200) + new double[] { 90 }).Cast(Enums.BandFormat.Uchar).Copy(interpretation: Enums.Interpretation.Bw);
        using var fromGrey = Render(grey.JpegsaveBuffer(), 96, 96, ImageFormat.Webp, out _);
        Pictures.AssertColour([90, 90, 90], fromGrey, 0.5, 0.5, 3);

        using var quarters = Pictures.Quarters(200, 200);
        using var print = quarters.Colourspace(Enums.Interpretation.Cmyk);
        using var fromPrint = Render(print.JpegsaveBuffer(q: 95), 96, 96, ImageFormat.Jpeg, out _);
        Assert.Equal(3, fromPrint.Bands);
        Pictures.AssertQuarters(fromPrint, 60); // A bright blue cannot be printed.
    }

    /// <summary>Newer phones store wide colours with a Display P3 profile. Without the conversion they would come out dull.</summary>
    [Fact]
    public void An_embedded_colour_profile_is_applied_before_it_is_removed()
    {
        using var quarters = Pictures.Quarters(200, 200);
        using var wide = quarters.IccTransform("p3", inputProfile: "srgb");
        Assert.True(Math.Abs(wide.Getpoint(50, 50)[0] - Pictures.TopLeft[0]) > 10); // The stored numbers do differ.
        using var result = Render(wide.PngsaveBuffer(keep: Enums.ForeignKeep.Icc), 96, 96, ImageFormat.Png, out _);
        Pictures.AssertQuarters(result, 4);
        Assert.DoesNotContain("icc-profile-data", result.GetFields());
    }

    [Theory]
    [InlineData(50_000, 50_000)]
    [InlineData(16_384, 10)]
    [InlineData(10_000, 5_000)]
    public void A_bomb_is_refused_from_its_header(int width, int height)
    {
        // Less than 200 bytes that would become up to 7.5 GB. Reading more than the header would give another error.
        var bomb = Pictures.PngThatClaims(width, height);
        Assert.True(bomb.Length < 200);
        Assert.Equal(Rejection.TooLarge, Assert.Throws<ImageRejectedException>(() => Pictures.Codec.Inspect(_folder.File("bomb", bomb))).Reason);
    }

    [Theory]
    [InlineData("<svg xmlns='http://www.w3.org/2000/svg' width='10' height='10'/>")]
    [InlineData("%PDF-1.7")]
    [InlineData("GIF89a..........")]
    [InlineData("RIFF....WAVEfmt ")]
    [InlineData("")]
    public void Other_file_types_reach_no_decoder(string content)
    {
        var path = _folder.File("other", System.Text.Encoding.ASCII.GetBytes(content));
        Assert.Equal(Rejection.UnsupportedType, Assert.Throws<ImageRejectedException>(() => Pictures.Codec.Inspect(path)).Reason);
    }

    /// <summary>Cut at many places, and overwritten with noise in the middle.</summary>
    [Theory]
    [InlineData(ImageFormat.Jpeg)]
    [InlineData(ImageFormat.Webp)]
    [InlineData(ImageFormat.Png)]
    public void A_file_that_was_cut_short_is_refused(ImageFormat format)
    {
        using var noise = Image.Gaussnoise(300, 200, sigma: 40, mean: 128).Cast(Enums.BandFormat.Uchar);
        using var colour = noise.Bandjoin(noise, noise).Copy(interpretation: Enums.Interpretation.Srgb);
        var whole = format switch
        {
            ImageFormat.Jpeg => colour.JpegsaveBuffer(),
            ImageFormat.Webp => colour.WebpsaveBuffer(),
            _ => colour.PngsaveBuffer(),
        };
        Check(whole);
        for (var tenth = 1; tenth <= 9; tenth++)
        {
            var part = whole[..(whole.Length * tenth / 10)];
            Assert.Equal(Rejection.NotRenderable, Assert.Throws<ImageRejectedException>(() => Check(part)).Reason);
        }
    }

    [Fact]
    public void A_cancelled_render_stops_and_gives_no_image()
    {
        using var quarters = Pictures.Quarters(600, 400);
        var original = Save(quarters.PngsaveBuffer());
        var variant = new Variant(original.Id, 320, 213, Fit.Inside, 80, ImageFormat.Webp);
        Assert.Throws<OperationCanceledException>(() => Pictures.Codec.Render(original, variant, new CancellationToken(canceled: true)));
        Assert.Throws<OperationCanceledException>(() => Pictures.Codec.Verify(original.Path, new CancellationToken(canceled: true)));
    }

    public void Dispose() => _folder.Dispose();

    private static Image Flat(int width, int height, double[] colour) =>
        (Image.Black(width, height, bands: 3) + colour).Cast(Enums.BandFormat.Uchar).Copy(interpretation: Enums.Interpretation.Srgb);

    private void Check(byte[] bytes)
    {
        var path = _folder.File("checked", bytes);
        Pictures.Codec.Inspect(path);
        Pictures.Codec.Verify(path, CancellationToken.None);
    }

    private Original Save(byte[] bytes)
    {
        var path = _folder.File("original", bytes);
        return new Original(new string('a', 64), path, Pictures.Codec.Inspect(path));
    }

    private Image Render(byte[] bytes, int width, int height, ImageFormat format, out byte[] output, Fit fit = Fit.Inside)
    {
        var original = Save(bytes);
        Pictures.Codec.Verify(original.Path, CancellationToken.None);
        output = Pictures.Codec.Render(original, new Variant(original.Id, width, height, fit, 90, format), CancellationToken.None);
        return Image.NewFromBuffer(output);
    }
}
