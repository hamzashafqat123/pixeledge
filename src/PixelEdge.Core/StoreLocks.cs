namespace PixelEdge.Core;

/// <summary>
/// Locks between processes. A lock is a file that is open and shared with nobody. The operating system closes it when the
/// process ends, however it ends, so a dead holder frees its lock at once and a slow holder keeps it for as long as it lives.
/// There is no timeout to guess. On Windows this is the share mode, on Linux .NET uses flock().
/// </summary>
public sealed class StoreLocks
{
    /// <summary>
    /// Many names share one lock file. Files that came and went would be unsafe on Linux: one process could lock a file
    /// that another has just deleted, and a third could lock its replacement.
    /// </summary>
    public const int Count = 4096;

    private readonly string _folder;

    public StoreLocks(string folder)
    {
        _folder = folder;
        Directory.CreateDirectory(folder);
        using var first = TryTake("self-test");
        using var second = first is null ? null : TryTake("self-test");
        if (second is not null)
        {
            throw new InvalidOperationException(
                $"Two handles could lock the same file in {folder}. File locks do not work there, and without them renders are not shared safely.");
        }
    }

    public FileStream? TryTake(int stripe) => TryTake(StripeName(stripe));

    public static string StripeName(int stripe) => stripe.ToString("x3", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Dispose the result to release the lock. Null means that someone holds it.</summary>
    public FileStream? TryTake(string name)
    {
        try
        {
            return new FileStream(Path.Combine(_folder, name), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 0);
        }
        catch (IOException e) when (IsInUse(e))
        {
            return null;
        }
    }

    /// <summary>True only for "another handle is in the way". A full disk must not look like a lock that is held.</summary>
    public static bool IsInUse(IOException error)
    {
        const int sharingViolation = 32, lockViolation = 33, linuxWouldBlock = 11, macWouldBlock = 35;
        var code = error.HResult & 0xFFFF;
        return OperatingSystem.IsWindows() ? code is sharingViolation or lockViolation
            : OperatingSystem.IsLinux() ? error.HResult == linuxWouldBlock
            : error.HResult == macWouldBlock;
    }
}
