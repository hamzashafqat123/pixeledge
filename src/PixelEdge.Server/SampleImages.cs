using NetVips;

namespace PixelEdge.Server;

/// <summary>The pictures of the demo. They are computed here, pixel by pixel, so there is no question about their licence.</summary>
public static class SampleImages
{
    private const int Width = 2400;
    private const int Height = 1600;

    private delegate (double R, double G, double B, double A) Painter(double x, double y);

    public static IEnumerable<(string Name, Func<byte[]> Make)> All { get; } =
    [
        ("Dunes", () => Paint(Dunes, alpha: false).JpegsaveBuffer(q: 92)),
        ("Contours", () => Paint(Contours, alpha: false).JpegsaveBuffer(q: 92)),
        ("Tiles", () => Paint(Tiles, alpha: false).JpegsaveBuffer(q: 92)),
        ("Rosette (transparent)", () => Paint(Rosette, alpha: true).PngsaveBuffer()),
    ];

    private static Image Paint(Painter painter, bool alpha)
    {
        var bands = alpha ? 4 : 3;
        var pixels = new byte[Width * Height * bands];
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                var (r, g, b, a) = painter(x / (double)Height, y / (double)Height);
                var at = ((y * Width) + x) * bands;
                (pixels[at], pixels[at + 1], pixels[at + 2]) = (Byte(r), Byte(g), Byte(b));
                if (alpha)
                {
                    pixels[at + 3] = Byte(a * 255);
                }
            }
        }

        using var raw = Image.NewFromMemory(pixels, Width, Height, bands, Enums.BandFormat.Uchar);
        return raw.Copy(interpretation: Enums.Interpretation.Srgb);
    }

    /// <summary>A low sun behind rows of hills.</summary>
    private static (double R, double G, double B, double A) Dunes(double x, double y)
    {
        var sky = Mix((22, 74, 76), (246, 196, 150), Math.Pow(Math.Clamp(y / 0.68, 0, 1), 1.4));
        var sun = Math.Sqrt(Square(x - 1.02) + Square(y - 0.47));
        var colour = Mix(sky, (255, 231, 196), Math.Clamp((0.135 - sun) * 500, 0, 1));
        colour = Mix(colour, (255, 178, 140), Math.Clamp(0.5 - (sun * 0.9), 0, 0.5));
        for (var i = 0; i < 6; i++)
        {
            var crest = 0.55 + (i * 0.075)
                + (0.045 * Math.Sin((x * (2.1 + (i * 0.5))) + (i * 1.9)))
                + (0.018 * Math.Sin((x * (6.3 - (i * 0.6))) + (i * 4.1)));
            var inside = Math.Clamp((y - crest) * 900, 0, 1);
            var hill = Mix(Mix((232, 132, 106), (12, 52, 52), i / 5.0), (250, 180, 140), Math.Clamp(0.32 - ((y - crest) * 3.4), 0, 0.32));
            colour = Mix(colour, hill, inside);
        }

        var grain = (Hash((int)(x * Height), (int)(y * Height)) - 0.5) * 9;
        return (colour.R + grain, colour.G + grain, colour.B + grain, 1);
    }

    /// <summary>Lines of equal height on a map of smooth noise.</summary>
    private static (double R, double G, double B, double A) Contours(double x, double y)
    {
        var warp = Noise((x * 1.7) + 9, (y * 1.7) + 4);
        var height = (0.62 * Noise((x * 2.4) + (warp * 1.5), (y * 2.4) + warp)) + (0.26 * Noise(x * 5.3, (y * 5.3) + warp)) + (0.12 * warp);
        var level = height * 15;
        var line = Math.Abs(level - Math.Round(level));
        var paper = Mix((14, 79, 74), (241, 238, 232), Math.Clamp((Math.Floor(level + 0.5) / 15 * 1.9) - 0.42, 0, 1));
        paper = Mix(paper, (255, 111, 94), Math.Floor(level + 0.5) is 10 ? 0.85 : 0);
        var colour = Mix((11, 40, 38), paper, Math.Clamp((line - 0.035) * 26, 0, 1));
        return (colour.R, colour.G, colour.B, 1);
    }

    /// <summary>Quarter circles in a grid, each turned at random.</summary>
    private static (double R, double G, double B, double A) Tiles(double x, double y)
    {
        const double size = 0.125;
        var (column, row) = ((int)(x / size), (int)(y / size));
        var (u, v) = ((x / size) - column, (y / size) - row);
        var pick = Hash(column + 7, row + 3);
        if (pick < 0.5)
        {
            u = 1 - u;
        }

        if (pick * 4 % 1 < 0.5)
        {
            v = 1 - v;
        }

        (double, double, double)[] palette = [(14, 79, 74), (241, 238, 232), (255, 111, 94), (111, 168, 160), (201, 151, 58), (24, 34, 38)];
        var first = (int)(Hash(column, row) * 6);
        var second = (first + 1 + (int)(Hash(row + 31, column) * 5)) % 6;
        var distance = Math.Sqrt((u * u) + (v * v));
        var colour = Mix(palette[first], palette[second], Math.Clamp((0.94 - distance) * 190, 0, 1));
        colour = Mix(colour, palette[first], Math.Clamp((0.46 - distance) * 190, 0, 1));
        return (colour.Item1, colour.Item2, colour.Item3, 1);
    }

    private static (double R, double G, double B, double A) Rosette(double x, double y)
    {
        var (dx, dy) = (x - 0.75, y - 0.5);
        var (radius, angle) = (Math.Sqrt((dx * dx) + (dy * dy)), Math.Atan2(dy, dx));
        var edge = 0.42 + (0.035 * Math.Cos(angle * 16));
        var alpha = Math.Clamp((edge - radius) * 700, 0, 1);
        var wave = Math.Sin((radius * 60) + (3 * Math.Cos(angle * 8)));
        var colour = Mix((14, 79, 74), (255, 111, 94), Math.Clamp((wave * 4) + 0.5, 0, 1));
        colour = Mix(colour, (241, 238, 232), Math.Clamp((0.13 - radius) * 700, 0, 1));
        return (colour.R, colour.G, colour.B, alpha);
    }

    private static (double R, double G, double B) Mix((double R, double G, double B) a, (double R, double G, double B) b, double t) =>
        (a.R + ((b.R - a.R) * t), a.G + ((b.G - a.G) * t), a.B + ((b.B - a.B) * t));

    private static double Noise(double x, double y)
    {
        var (column, row) = ((int)Math.Floor(x), (int)Math.Floor(y));
        var (u, v) = (Smooth(x - column), Smooth(y - row));
        var top = Hash(column, row) + ((Hash(column + 1, row) - Hash(column, row)) * u);
        var bottom = Hash(column, row + 1) + ((Hash(column + 1, row + 1) - Hash(column, row + 1)) * u);
        return top + ((bottom - top) * v);
    }

    private static double Smooth(double t) => t * t * t * ((t * ((t * 6) - 15)) + 10);

    private static double Square(double x) => x * x;

    private static double Hash(int x, int y)
    {
        unchecked
        {
            var h = ((uint)x * 374761393) + ((uint)y * 668265263);
            h = (h ^ (h >> 13)) * 1274126177;
            return (h ^ (h >> 16)) / (double)uint.MaxValue;
        }
    }

    private static byte Byte(double value) => (byte)Math.Clamp(Math.Round(value), 0, 255);
}
