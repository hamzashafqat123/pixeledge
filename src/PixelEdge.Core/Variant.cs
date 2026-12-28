using System.Security.Cryptography;
using System.Text;

namespace PixelEdge.Core;

/// <summary>
/// The canonical form of a request: exactly what will be rendered. Two requests that would give the same picture have the
/// same variant, and the variant names the file in the store.
/// </summary>
public sealed record Variant(string OriginalId, int Width, int Height, Fit Fit, int Quality, ImageFormat Format)
{
    /// <summary>Part of every name. Raise it when the renderer changes, and old files are no longer found.</summary>
    private const string RendererVersion = "r1";

    /// <summary>Widths that are rendered. A request gets the next one up, so the number of files per original is limited.</summary>
    public static readonly IReadOnlyList<int> WidthSteps =
        [16, 32, 64, 96, 128, 160, 240, 320, 480, 640, 800, 960, 1200, 1440, 1600, 1920, 2400, 2880, 3840];

    private const int QualityStep = 5;

    /// <summary>Letters, digits, '-' and '.' only, whatever the client sent.</summary>
    public string FileName { get; } = FormattableString.Invariant(
        $"{RendererVersion}-{Width}x{Height}-{(Fit == Fit.Cover ? "cover" : "inside")}{(Format == ImageFormat.Png ? "" : $"-q{Quality}")}.{Extension(Format)}");

    /// <summary>One of the lock files. A fixed number of them never has to be cleaned up.</summary>
    public int Stripe => StripeOf($"{OriginalId}/{FileName}");

    public static Variant Resolve(ImageRequest request, Original original, ImageFormat negotiated)
    {
        var (width, height, fit) = request.Fit == Fit.Cover
            ? Cover(request.Width!.Value, request.Height!.Value, original.Facts)
            : Inside(request.Width, request.Height, original.Facts);

        var format = request.Format ?? negotiated;
        var quality = format == ImageFormat.Png
            ? 0 // PNG is lossless.
            : Math.Clamp((int)Math.Round(request.Quality / (double)QualityStep, MidpointRounding.AwayFromZero) * QualityStep, 10, 95);
        return new Variant(original.Id, width, height, fit, quality, format);
    }

    public static string Extension(ImageFormat format) => format switch
    {
        ImageFormat.Jpeg => "jpg",
        ImageFormat.Webp => "webp",
        _ => "png",
    };

    public static string ContentType(ImageFormat format) => format switch
    {
        ImageFormat.Jpeg => "image/jpeg",
        ImageFormat.Webp => "image/webp",
        _ => "image/png",
    };

    public static int StripeOf(string name)
    {
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(name));
        return ((hash[0] << 8) | hash[1]) % StoreLocks.Count;
    }

    /// <summary>The shape is that of the original, so the width alone decides: the first step that fills the box on one side.</summary>
    private static (int Width, int Height, Fit Fit) Inside(int? boxWidth, int? boxHeight, ImageFacts facts)
    {
        var width = NextStep(facts.Width, step => step >= boxWidth || HeightInside(step, facts) >= boxHeight);
        return (width, HeightInside(width, facts), Fit.Inside);
    }

    /// <summary>The shape is that of the box. A box larger than the original shrinks until it fits, so nothing is ever enlarged.</summary>
    private static (int Width, int Height, Fit Fit) Cover(int boxWidth, int boxHeight, ImageFacts facts)
    {
        var largest = (int)Math.Clamp((long)facts.Height * boxWidth / boxHeight, 1, facts.Width);
        var width = NextStep(largest, step => step >= boxWidth);
        var height = (int)Math.Clamp(RoundedOf((long)width * boxHeight, boxWidth), 1, facts.Height);
        return height == HeightInside(width, facts) ? (width, height, Fit.Inside) : (width, height, Fit.Cover);
    }

    private static int HeightInside(int width, ImageFacts facts) =>
        (int)Math.Clamp(RoundedOf((long)width * facts.Height, facts.Width), 1, facts.Height);

    private static int NextStep(int largest, Func<int, bool> isEnough)
    {
        foreach (var step in WidthSteps)
        {
            if (step >= largest || isEnough(step))
            {
                return Math.Min(step, largest);
            }
        }

        return WidthSteps[^1];
    }

    private static long RoundedOf(long a, long b) => (a + (b / 2)) / b;
}
