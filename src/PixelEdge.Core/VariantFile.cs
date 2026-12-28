using System.Buffers.Binary;
using System.Security.Cryptography;

namespace PixelEdge.Core;

/// <summary>
/// A variant on disk: a header of 48 bytes, then the image. The header holds the length, so a file that was cut short is
/// recognised when it is opened, and the SHA-256 of the image, which is the ETag.
/// </summary>
public static class VariantFile
{
    public const int HeaderBytes = 48;

    private static ReadOnlySpan<byte> Magic => "PXEDGE1\n"u8;

    public static byte[] HeaderFor(byte[] image)
    {
        var header = new byte[HeaderBytes];
        Magic.CopyTo(header);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(8), image.LongLength);
        SHA256.HashData(image, header.AsSpan(16));
        return header;
    }

    public static string TagOf(byte[] image) => Convert.ToHexString(SHA256.HashData(image)).ToLowerInvariant();

    /// <summary>Returns the ETag and leaves the stream at the start of the image, or null if the file is not complete.</summary>
    public static string? ReadHeader(FileStream file)
    {
        Span<byte> header = stackalloc byte[HeaderBytes];
        if (file.ReadAtLeast(header, HeaderBytes, throwOnEndOfStream: false) < HeaderBytes
            || !header[..8].SequenceEqual(Magic)
            || BinaryPrimitives.ReadInt64LittleEndian(header[8..]) != file.Length - HeaderBytes)
        {
            return null;
        }

        return Convert.ToHexString(header[16..]).ToLowerInvariant();
    }
}

/// <summary>The image part of an open variant file, as a stream that starts at 0.</summary>
public sealed class ImageStream(FileStream file) : Stream
{
    public override bool CanRead => true;

    public override bool CanSeek => true;

    public override bool CanWrite => false;

    public override long Length => file.Length - VariantFile.HeaderBytes;

    public override long Position
    {
        get => file.Position - VariantFile.HeaderBytes;
        set => file.Position = value >= 0 ? value + VariantFile.HeaderBytes : throw new ArgumentOutOfRangeException(nameof(value));
    }

    public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
    {
        SeekOrigin.Begin => offset,
        SeekOrigin.Current => Position + offset,
        _ => Length + offset,
    };

    public override int Read(byte[] buffer, int offset, int count) => file.Read(buffer, offset, count);

    public override int Read(Span<byte> buffer) => file.Read(buffer);

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => file.ReadAsync(buffer, cancellationToken);

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        file.ReadAsync(buffer, offset, count, cancellationToken);

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            file.Dispose();
        }

        base.Dispose(disposing);
    }
}
