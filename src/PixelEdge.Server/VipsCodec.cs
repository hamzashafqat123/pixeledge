using NetVips;
using PixelEdge.Core;

namespace PixelEdge.Server;

/// <summary>
/// The image work, done by libvips. It reads a picture in strips, so memory depends little on the size of the original,
/// and it stops soon after it is told to.
/// </summary>
public sealed class VipsCodec : IImageCodec
{
    private const int LargestSide = 16_383; // The limit of WebP.
    private readonly long _maxPixels;

    public VipsCodec(PixelEdgeOptions options)
    {
        _maxPixels = options.MaxPixels;
        if (!ModuleInitializer.VipsInitialized)
        {
            throw new InvalidOperationException("The native library libvips could not be loaded.", ModuleInitializer.Exception);
        }

        // Its own cache of recent operations would hold memory and open files. Results are cached in the store.
        Cache.Max = 0;
        NetVips.NetVips.Concurrency = Math.Min(2, Environment.ProcessorCount); // Threads per render.
        NetVips.NetVips.BlockUntrusted = true;

        // A broken upload is an ordinary answer with status 422. It must not be able to fill the log of the server.
        Log.SetLogHandler("VIPS", Enums.LogLevelFlags.Warning, (_, _, _) => { });
    }

    public ImageFacts Inspect(string path)
    {
        var format = FormatOf(path);
        try
        {
            using var header = Open(path, format);
            var (width, height) = ((long)header.Width, (long)header.Height);
            if (width > LargestSide || height > LargestSide || width * height > _maxPixels)
            {
                throw new ImageRejectedException(
                    Rejection.TooLarge, $"The image is {width} x {height}. The limits are {_maxPixels} pixels and {LargestSide} per side.");
            }

            var turned = header.Contains("orientation") && header.Get("orientation") is int and >= 5 and <= 8;
            return new ImageFacts(format, turned ? header.Height : header.Width, turned ? header.Width : header.Height, header.HasAlpha());
        }
        catch (VipsException e)
        {
            throw Broken(e);
        }
    }

    public void Verify(string path, CancellationToken stop)
    {
        try
        {
            using var image = Open(path, FormatOf(path));
            image.SetProgress(null, stop);
            image.Avg(); // The cheapest operation that needs every pixel.
        }
        catch (VipsException e)
        {
            stop.ThrowIfCancellationRequested();
            throw Broken(e);
        }

        stop.ThrowIfCancellationRequested();
    }

    public byte[] Render(Original original, Variant variant, CancellationToken stop)
    {
        try
        {
            using var header = Open(original.Path, original.Facts.Format);
            var hasProfile = header.Contains("icc-profile-data");
            using var file = Source.NewFromFile(original.Path);

            // Applies the EXIF orientation, and lets the decoder skip detail that would be thrown away. The variant already
            // has the exact size, so nothing is left to decide here. The exact conversion from an embedded colour profile
            // takes several times as long as everything else, so it is done only if there is one.
            using var small = Image.ThumbnailSource(
                file,
                variant.Width,
                height: variant.Height,
                size: variant.Fit == Fit.Cover ? null : Enums.Size.Force,
                crop: variant.Fit == Fit.Cover ? Enums.Interesting.Centre : null,
                outputProfile: hasProfile ? "srgb" : null,
                failOn: Enums.FailOn.Warning);
            using var colour = small.Colourspace(Enums.Interpretation.Srgb);
            using var eightBit = colour.Cast(Enums.BandFormat.Uchar);
            using var ready = variant.Format == ImageFormat.Jpeg && eightBit.HasAlpha()
                ? eightBit.Flatten(background: [255, 255, 255])
                : eightBit.Copy();
            ready.SetProgress(null, stop);

            // ForeignKeep.None: no GPS position, camera serial number, thumbnail or colour profile leaves the server.
            var image = variant.Format switch
            {
                ImageFormat.Jpeg => ready.JpegsaveBuffer(q: variant.Quality, optimizeCoding: true, interlace: false, keep: Enums.ForeignKeep.None),
                ImageFormat.Webp => ready.WebpsaveBuffer(q: variant.Quality, effort: 4, keep: Enums.ForeignKeep.None),
                _ => ready.PngsaveBuffer(compression: 6, keep: Enums.ForeignKeep.None),
            };
            stop.ThrowIfCancellationRequested();
            return image;
        }
        catch (VipsException e)
        {
            stop.ThrowIfCancellationRequested();
            throw Broken(e);
        }
    }

    /// <summary>Only these three decoders are ever called. libvips would also open PDF, SVG and others if it were allowed to choose.</summary>
    private static Image Open(string path, ImageFormat format)
    {
        const Enums.Access access = Enums.Access.Sequential;
        const Enums.FailOn failOn = Enums.FailOn.Warning;
        return format switch
        {
            ImageFormat.Jpeg => Image.Jpegload(path, access: access, failOn: failOn),
            ImageFormat.Webp => Image.Webpload(path, access: access, failOn: failOn),
            _ => Image.Pngload(path, access: access, failOn: failOn),
        };
    }

    /// <summary>The first bytes decide. Neither the file name nor the Content-Type is trusted.</summary>
    private static ImageFormat FormatOf(string path)
    {
        Span<byte> start = stackalloc byte[12];
        using (var file = File.OpenRead(path))
        {
            start = start[..file.ReadAtLeast(start, start.Length, throwOnEndOfStream: false)];
        }

        if (start.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]))
        {
            return ImageFormat.Jpeg;
        }

        if (start.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]))
        {
            return ImageFormat.Png;
        }

        if (start.Length == 12 && start.StartsWith("RIFF"u8) && start[8..].SequenceEqual("WEBP"u8))
        {
            return ImageFormat.Webp;
        }

        throw new ImageRejectedException(Rejection.UnsupportedType, "Only JPEG, PNG and WebP files are accepted.");
    }

    private static ImageRejectedException Broken(VipsException error) =>
        new(Rejection.NotRenderable, "The file is damaged or not a complete image.", error);
}
