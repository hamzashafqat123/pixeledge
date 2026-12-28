namespace PixelEdge.Core;

/// <summary>An image that is ready to be sent, open on disk or in memory. The tag is the SHA-256 of its bytes.</summary>
public sealed record StoredImage(string Tag, Stream Content);

/// <summary>
/// The variants on disk. Reading needs no lock. Everything that changes the folder (writing, publishing, removing) is done
/// by whoever holds the lock of the variant's stripe.
/// </summary>
public sealed class VariantStore
{
    private readonly PixelEdgeOptions _options;
    private readonly string _variants;
    private readonly string _temporary;
    private readonly IPausePoints _pause;
    private long _writtenSinceSweep;

    public VariantStore(PixelEdgeOptions options, IPausePoints? pause = null)
    {
        _options = options;
        _pause = pause ?? new NoPausePoints();
        _variants = Path.Combine(options.Store, "variants");
        _temporary = Path.Combine(options.Store, "tmp");
        Directory.CreateDirectory(_variants);
        Directory.CreateDirectory(_temporary);
        Locks = new StoreLocks(Path.Combine(options.Store, "locks"));
    }

    public StoreLocks Locks { get; }

    /// <summary>Bytes that this process has added since the last sweep.</summary>
    public long WrittenSinceSweep => Interlocked.Read(ref _writtenSinceSweep);

    /// <summary>Opens a variant for reading, or returns null. While the result is open, the variant is not removed.</summary>
    public StoredImage? TryOpen(Variant variant)
    {
        var path = PathOf(variant);
        FileStream? file = null;
        try
        {
            // FileShare.Read without Delete: on Windows nobody can delete the file now, and on Linux .NET takes a shared
            // lock that Remove() respects.
            file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 0, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (VariantFile.ReadHeader(file) is not { } tag)
            {
                file.Dispose();
                return null; // Cut short, for example by a power failure. It is made again.
            }

            Touch(path);
            return new StoredImage(tag, new ImageStream(file));
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException || (e is IOException io && StoreLocks.IsInUse(io)))
        {
            file?.Dispose();
            return null; // Not there, or being removed at this moment.
        }
        catch
        {
            file?.Dispose();
            throw;
        }
    }

    public bool Contains(Variant variant)
    {
        using var content = TryOpen(variant)?.Content;
        return content is not null;
    }

    /// <summary>
    /// Makes a finished image visible in one step. The caller holds the lock of the variant's stripe, so the one temporary
    /// file of that stripe is his, and whatever a dead process left in it is overwritten.
    /// </summary>
    public async Task PublishAsync(Variant variant, byte[] image, CancellationToken stop)
    {
        var temporary = Path.Combine(_temporary, StoreLocks.StripeName(variant.Stripe));
        await using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 0, useAsync: true))
        {
            await file.WriteAsync(VariantFile.HeaderFor(image), stop);
            var half = image.Length / 2;
            await file.WriteAsync(image.AsMemory(0, half), stop);
            await _pause.ReachedAsync(PausePoint.HalfWritten, stop);
            await file.WriteAsync(image.AsMemory(half), stop);
            file.Flush(flushToDisk: true); // First the bytes, then the name. Otherwise a power failure could keep only the name.
        }

        await _pause.ReachedAsync(PausePoint.BeforePublish, stop);
        var path = PathOf(variant);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await FileMoves.MoveAsync(temporary, path, overwrite: true, stop); // Only a broken file can be in the way.
        Interlocked.Add(ref _writtenSinceSweep, image.LongLength);
    }

    /// <summary>
    /// Removes the least recently used variants until the rest takes at most 90% of the limit. One process at a time does
    /// this; the others return null at once.
    /// </summary>
    public SweepResult? Sweep(CancellationToken stop = default)
    {
        using var sweeper = Locks.TryTake("sweep");
        if (sweeper is null)
        {
            return null;
        }

        Interlocked.Exchange(ref _writtenSinceSweep, 0);
        RemoveLeftovers(stop);
        var files = new DirectoryInfo(_variants).EnumerateFiles("*", SearchOption.AllDirectories)
            .Select(file => (file.FullName, file.Length, file.LastWriteTimeUtc)).ToList();
        var bytes = files.Sum(file => file.Length);
        var (removed, inUse) = (0, 0);
        if (bytes > _options.VariantBytes)
        {
            var target = _options.VariantBytes / 10 * 9;
            foreach (var (path, length, lastUse) in files.OrderBy(file => file.LastWriteTimeUtc))
            {
                stop.ThrowIfCancellationRequested();
                if (bytes <= target)
                {
                    break;
                }

                if (Remove(path, lastUse))
                {
                    bytes -= length;
                    removed++;
                }
                else
                {
                    inUse++;
                }
            }
        }

        return new SweepResult(files.Count - removed, bytes, removed, inUse);
    }

    private string PathOf(Variant variant) => Path.Combine(_variants, variant.OriginalId[..2], variant.OriginalId, variant.FileName);

    private bool Remove(string path, DateTime lastUse)
    {
        var name = $"{Path.GetFileName(Path.GetDirectoryName(path))}/{Path.GetFileName(path)}";
        using var render = Locks.TryTake(Variant.StripeOf(name));
        if (render is null)
        {
            return false; // Someone is making this variant or one that shares its lock.
        }

        try
        {
            if (File.GetLastWriteTimeUtc(path) != lastUse)
            {
                return false; // Used since the list was made, so it is no longer one of the oldest.
            }

            // Opening it for ourselves alone fails while anyone reads it, on both systems. DeleteOnClose removes it before
            // that exclusive hold ends, so no reader can come in between.
            using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, bufferSize: 1, FileOptions.DeleteOnClose);
            return true;
        }
        catch (FileNotFoundException)
        {
            return true;
        }
        catch (Exception e) when (e is UnauthorizedAccessException || (e is IOException io && StoreLocks.IsInUse(io)))
        {
            return false;
        }
    }

    private void Touch(string path)
    {
        try
        {
            var now = DateTime.UtcNow;
            if (now - File.GetLastWriteTimeUtc(path) > _options.TouchInterval)
            {
                File.SetLastWriteTimeUtc(path, now);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The order of eviction is a little less exact. The answer is not affected.
        }
    }

    /// <summary>Half-written files of processes that died. There can be at most one per lock, and an upload is never this old.</summary>
    private void RemoveLeftovers(CancellationToken stop)
    {
        foreach (var file in new DirectoryInfo(_temporary).EnumerateFiles())
        {
            stop.ThrowIfCancellationRequested();
            var isUpload = file.Name.StartsWith(OriginalStore.UploadPrefix, StringComparison.Ordinal);
            if (isUpload && DateTime.UtcNow - file.LastWriteTimeUtc < TimeSpan.FromHours(1))
            {
                continue;
            }

            using var owner = isUpload ? null : Locks.TryTake(file.Name);
            if (isUpload || owner is not null)
            {
                try
                {
                    file.Delete();
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // Another program has it open. The next sweep tries again.
                }
            }
        }
    }
}

public sealed record SweepResult(int Files, long Bytes, int Removed, int InUse);
