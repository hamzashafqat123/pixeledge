namespace PixelEdge.Core;

public enum ImageFormat
{
    Jpeg,
    Webp,
    Png,
}

public enum Fit
{
    /// <summary>The whole picture, no larger than the box.</summary>
    Inside,

    /// <summary>The box completely filled; what sticks out is cut off evenly on both sides.</summary>
    Cover,
}

/// <summary>What the header of an original says. Width and height are those a viewer sees, after the EXIF orientation.</summary>
public sealed record ImageFacts(ImageFormat Format, int Width, int Height, bool HasAlpha);

/// <summary>An original in the store. The id is the SHA-256 of its bytes, so the facts can never change.</summary>
public sealed record Original(string Id, string Path, ImageFacts Facts);

/// <summary>The only thing the core needs from an image library.</summary>
public interface IImageCodec
{
    /// <summary>Reads the header only. Throws <see cref="ImageRejectedException"/> before any pixel is decoded.</summary>
    ImageFacts Inspect(string path);

    /// <summary>Decodes every pixel once, so that a broken file is found at upload and not at every request.</summary>
    void Verify(string path, CancellationToken stop);

    byte[] Render(Original original, Variant variant, CancellationToken stop);
}

public abstract class PixelEdgeException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The request itself is wrong.</summary>
public sealed class BadRequestException(string message) : PixelEdgeException(message);

public sealed class OriginalNotFoundException(string id) : PixelEdgeException($"There is no original {id}.");

public enum Rejection
{
    UnsupportedType,
    TooLarge,
    NotRenderable,
}

/// <summary>The file cannot be accepted as an image.</summary>
public sealed class ImageRejectedException(Rejection reason, string message, Exception? inner = null) : PixelEdgeException(message, inner)
{
    public Rejection Reason { get; } = reason;
}

/// <summary>Too much work is waiting, or the work took too long. The client should come back later.</summary>
public sealed class BusyException(string message) : PixelEdgeException(message);
