namespace PixelEdge.Core;

public sealed record PixelEdgeOptions
{
    /// <summary>A folder that every server process shares. It must be on a local disk, because file locks are part of the design.</summary>
    public string Store { get; init; } = "store";

    /// <summary>Renders at the same time in this process.</summary>
    public int MaxRenders { get; init; } = 2;

    /// <summary>Further variants that may wait. One more is refused with 503.</summary>
    public int MaxQueue { get; init; } = 64;

    /// <summary>The longest that one render may take.</summary>
    public TimeSpan RenderTimeout { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>The longest that one request waits, for its turn and for the render together.</summary>
    public TimeSpan WaitLimit { get; init; } = TimeSpan.FromSeconds(30);

    public long MaxUploadBytes { get; init; } = 20 * 1024 * 1024;

    /// <summary>Width times height of an original, read from its header before anything is decoded.</summary>
    public long MaxPixels { get; init; } = 40_000_000;

    /// <summary>When the variants take more than this, the least recently used are removed. Originals do not count.</summary>
    public long VariantBytes { get; init; } = 512L * 1024 * 1024;

    /// <summary>How often to look at the size of the store, even if this process has added nothing.</summary>
    public TimeSpan SweepInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The time of last use is written at most this often per variant, so that a hit rarely costs a disk write.</summary>
    public TimeSpan TouchInterval { get; init; } = TimeSpan.FromMinutes(1);

    public PixelEdgeOptions Validated()
    {
        Require(!string.IsNullOrWhiteSpace(Store), nameof(Store));
        Require(MaxRenders is >= 1 and <= 256, nameof(MaxRenders));
        Require(MaxQueue is >= 0 and <= 100_000, nameof(MaxQueue));
        Require(RenderTimeout > TimeSpan.Zero && RenderTimeout <= TimeSpan.FromHours(1), nameof(RenderTimeout));
        Require(WaitLimit > TimeSpan.Zero && WaitLimit <= TimeSpan.FromHours(1), nameof(WaitLimit));
        Require(MaxUploadBytes is > 0 and <= int.MaxValue, nameof(MaxUploadBytes));
        Require(MaxPixels > 0, nameof(MaxPixels));
        Require(VariantBytes >= 0, nameof(VariantBytes));
        Require(SweepInterval > TimeSpan.Zero && SweepInterval <= TimeSpan.FromDays(1), nameof(SweepInterval));
        Require(TouchInterval >= TimeSpan.Zero, nameof(TouchInterval));
        return this with { Store = Path.GetFullPath(Store) };
    }

    private static void Require(bool holds, string name)
    {
        if (!holds)
        {
            throw new InvalidOperationException($"The setting PixelEdge:{name} is missing or not valid.");
        }
    }
}
