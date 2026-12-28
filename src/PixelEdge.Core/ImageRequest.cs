using System.Globalization;

namespace PixelEdge.Core;

/// <summary>What a client asked for, before anything is known about the original. A null format means "choose from Accept".</summary>
public sealed record ImageRequest(int? Width, int? Height, Fit Fit, int Quality, ImageFormat? Format)
{
    public const int DefaultQuality = 80;
    private const int LargestSide = 10_000;

    /// <summary>
    /// Reads the query parameters. Unknown and repeated ones are errors: if they were ignored, every invented parameter
    /// would be another entry in every cache in front of this service.
    /// </summary>
    public static ImageRequest Parse(IEnumerable<KeyValuePair<string, string>> parameters)
    {
        int? width = null, height = null;
        var (fit, quality, density) = (Fit.Inside, DefaultQuality, 1m);
        ImageFormat? format = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, value) in parameters)
        {
            if (!seen.Add(name))
            {
                throw new BadRequestException("A parameter was given twice.");
            }

            switch (name)
            {
                case "w":
                    width = Number(name, value, LargestSide);
                    break;
                case "h":
                    height = Number(name, value, LargestSide);
                    break;
                case "q":
                    quality = Number(name, value, 100);
                    break;
                case "fit":
                    fit = value switch
                    {
                        "inside" => Fit.Inside,
                        "cover" => Fit.Cover,
                        _ => throw new BadRequestException("fit must be inside or cover."),
                    };
                    break;
                case "dpr":
                    density = value switch
                    {
                        "1" => 1m,
                        "1.5" => 1.5m,
                        "2" => 2m,
                        "3" => 3m,
                        _ => throw new BadRequestException("dpr must be 1, 1.5, 2 or 3."),
                    };
                    break;
                case "fmt":
                    format = value switch
                    {
                        "auto" => null,
                        "jpeg" or "jpg" => ImageFormat.Jpeg,
                        "webp" => ImageFormat.Webp,
                        "png" => ImageFormat.Png,
                        _ => throw new BadRequestException("fmt must be auto, jpeg, webp or png."),
                    };
                    break;
                default:
                    throw new BadRequestException("Unknown parameter. Use w, h, fit, q, fmt and dpr.");
            }
        }

        if (fit == Fit.Cover && (width is null || height is null))
        {
            throw new BadRequestException("fit=cover needs both w and h.");
        }

        return new ImageRequest(Scaled(width, density), Scaled(height, density), fit, quality, format);
    }

    private static int? Scaled(int? side, decimal density) => side is { } value ? (int)Math.Ceiling(value * density) : null;

    private static int Number(string name, string value, int max) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= 1 && number <= max
            ? number
            : throw new BadRequestException($"{name} must be a whole number from 1 to {max}.");
}
