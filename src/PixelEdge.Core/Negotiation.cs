using System.Globalization;

namespace PixelEdge.Core;

/// <summary>Chooses an output format from an Accept header (RFC 9110, section 12.5.1).</summary>
public static class Negotiation
{
    /// <summary>
    /// WebP only if the client names it. A wildcard is not enough: clients that send only a wildcard include old ones that
    /// cannot show WebP. If nothing fits, the fallback is sent anyway, which the RFC allows.
    /// </summary>
    public static ImageFormat Choose(string? accept, bool hasAlpha)
    {
        var fallback = hasAlpha ? ImageFormat.Png : ImageFormat.Jpeg;
        if (string.IsNullOrEmpty(accept))
        {
            return fallback;
        }

        double? webp = null, exact = null, anyImage = null, anything = null;
        foreach (var range in accept.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = range.Split(';', StringSplitOptions.TrimEntries);
            var weight = WeightIn(parts);
            var type = parts[0].ToLowerInvariant();
            if (type == "image/webp")
            {
                webp = weight;
            }
            else if (type == Variant.ContentType(fallback))
            {
                exact = weight;
            }
            else if (type == "image/*")
            {
                anyImage = weight;
            }
            else if (type == "*/*")
            {
                anything = weight;
            }
        }

        var other = exact ?? anyImage ?? anything ?? 0;
        return webp > 0 && webp >= other ? ImageFormat.Webp : fallback;
    }

    private static double WeightIn(string[] parts)
    {
        foreach (var part in parts.Skip(1))
        {
            if (part.StartsWith("q=", StringComparison.OrdinalIgnoreCase))
            {
                return double.TryParse(part.AsSpan(2), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var weight)
                    ? Math.Clamp(weight, 0, 1)
                    : 0;
            }
        }

        return 1;
    }
}
