namespace PixelEdge.Core;

public enum PausePoint
{
    Rendering,
    HalfWritten,
    BeforePublish,
}

/// <summary>Places where a test can hold a process, to kill it at exactly that moment. In normal use nothing happens here.</summary>
public interface IPausePoints
{
    Task ReachedAsync(PausePoint point, CancellationToken stop);
}

public sealed class NoPausePoints : IPausePoints
{
    public Task ReachedAsync(PausePoint point, CancellationToken stop) => Task.CompletedTask;
}
