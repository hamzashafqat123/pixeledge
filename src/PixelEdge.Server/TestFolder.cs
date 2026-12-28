using System.Globalization;
using PixelEdge.Core;

namespace PixelEdge.Server;

/// <summary>
/// The other half of the process tests. It stands between the coordination code and the image library and writes a line for
/// every call, before the work begins. The tests count these lines, not a counter kept by the code they are testing.
/// While the file hold-X exists, a process that reaches point X says so in a file and waits there.
/// </summary>
public sealed class TestFolder(string folder) : IPausePoints
{
    private readonly object _gate = new();

    public IImageCodec Watch(IImageCodec codec) => new WatchedCodec(codec, this);

    public async Task ReachedAsync(PausePoint point, CancellationToken stop)
    {
        var hold = Path.Combine(folder, $"hold-{point}");
        if (!File.Exists(hold))
        {
            return;
        }

        Append($"at-{point}", Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        while (File.Exists(hold))
        {
            await Task.Delay(20, stop);
        }
    }

    /// <summary>One file per process and kind, so two processes never write to the same file.</summary>
    private void Append(string kind, string line)
    {
        lock (_gate)
        {
            File.AppendAllText(Path.Combine(folder, $"{kind}.{Environment.ProcessId}.log"), line + "\n");
        }
    }

    private sealed class WatchedCodec(IImageCodec inner, TestFolder folder) : IImageCodec
    {
        public ImageFacts Inspect(string path) => inner.Inspect(path);

        public void Verify(string path, CancellationToken stop) => inner.Verify(path, stop);

        public byte[] Render(Original original, Variant variant, CancellationToken stop)
        {
            folder.Append("renders", $"{original.Id}/{variant.FileName}");
            folder.ReachedAsync(PausePoint.Rendering, stop).GetAwaiter().GetResult();
            return inner.Render(original, variant, stop);
        }
    }
}
