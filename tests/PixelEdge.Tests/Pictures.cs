using NetVips;
using PixelEdge.Core;

namespace PixelEdge.Tests;

/// <summary>Test pictures with four coloured quarters, so that a turn, a flip or a wrong crop is visible.</summary>
public static class Pictures
{
    public static readonly double[] TopLeft = [220, 40, 40];
    public static readonly double[] TopRight = [40, 180, 60];
    public static readonly double[] BottomLeft = [50, 70, 210];
    public static readonly double[] BottomRight = [235, 200, 60];

    public static readonly PixelEdgeOptions Options = new();
    public static readonly PixelEdge.Server.VipsCodec Codec = new(Options);

    public static Image Quarters(int width, int height)
    {
        Image Flat(double[] colour) => (Image.Black(width / 2, height / 2, bands: 3) + colour).Cast(Enums.BandFormat.Uchar).Copy(interpretation: Enums.Interpretation.Srgb);
        return Flat(TopLeft).Join(Flat(TopRight), Enums.Direction.Horizontal)
            .Join(Flat(BottomLeft).Join(Flat(BottomRight), Enums.Direction.Horizontal), Enums.Direction.Vertical);
    }

    public static void AssertQuarters(Image image, double tolerance = 14)
    {
        AssertColour(TopLeft, image, 0.25, 0.25, tolerance);
        AssertColour(TopRight, image, 0.75, 0.25, tolerance);
        AssertColour(BottomLeft, image, 0.25, 0.75, tolerance);
        AssertColour(BottomRight, image, 0.75, 0.75, tolerance);
    }

    public static void AssertColour(double[] expected, Image image, double x, double y, double tolerance = 14)
    {
        var actual = image.Getpoint((int)(image.Width * x), (int)(image.Height * y));
        for (var band = 0; band < 3; band++)
        {
            Assert.True(
                Math.Abs(expected[band] - actual[band]) <= tolerance,
                $"At {x:p0}, {y:p0}: expected {string.Join(',', expected)}, got {string.Join(',', actual)}.");
        }
    }

    /// <summary>A PNG that claims any size and has almost no data. The checksum of the header is right.</summary>
    public static byte[] PngThatClaims(int width, int height)
    {
        static byte[] Chunk(string type, byte[] data)
        {
            byte[] body = [.. System.Text.Encoding.ASCII.GetBytes(type), .. data];
            return [.. BigEndian(data.Length), .. body, .. BigEndian((int)Crc(body))];
        }

        using var packed = new MemoryStream();
        using (var zlib = new System.IO.Compression.ZLibStream(packed, System.IO.Compression.CompressionLevel.SmallestSize, leaveOpen: true))
        {
            zlib.Write(new byte[1000]);
        }

        return
        [
            0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
            .. Chunk("IHDR", [.. BigEndian(width), .. BigEndian(height), 8, 2, 0, 0, 0]),
            .. Chunk("IDAT", packed.ToArray()),
            .. Chunk("IEND", []),
        ];
    }

    private static byte[] BigEndian(int value) => [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];

    private static uint Crc(byte[] data)
    {
        var crc = uint.MaxValue;
        foreach (var value in data)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc >> 1) ^ (0xEDB88320u & (uint)-(crc & 1));
            }
        }

        return ~crc;
    }
}
