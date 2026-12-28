using PixelEdge.Core;

namespace PixelEdge.Tests;

/// <summary>The files themselves: publishing, reading, removing, and the locks. The process tests do the same with real servers.</summary>
public sealed class StoreTests : IDisposable
{
    private readonly TemporaryFolder _folder = new();

    [Fact]
    public async Task What_is_published_is_read_back_with_its_hash()
    {
        var store = Store();
        var (variant, image) = (VariantOf(320), Bytes(5000));
        Assert.Null(store.TryOpen(variant));
        await PublishAsync(store, variant, image);
        var stored = store.TryOpen(variant)!;
        await using var content = stored.Content;
        Assert.Equal(VariantFile.TagOf(image), stored.Tag);
        Assert.Equal(image, ReadAll(content));

        content.Position = 4990; // As for a range request.
        Assert.Equal(image[4990..], ReadAll(content));
        Assert.Empty(Directory.GetFiles(Path.Combine(_folder.Path, "tmp")));
    }

    [Fact]
    public async Task A_file_that_was_cut_short_counts_as_missing_and_is_replaced()
    {
        var store = Store();
        var (variant, image) = (VariantOf(320), Bytes(300));
        await PublishAsync(store, variant, image);
        var path = Assert.Single(Files());
        var whole = File.ReadAllBytes(path);
        for (var length = 0; length < whole.Length; length++)
        {
            File.WriteAllBytes(path, whole[..length]);
            Assert.Null(store.TryOpen(variant));
        }

        File.WriteAllBytes(path, new byte[whole.Length]); // The right length, but the data never reached the disk.
        Assert.Null(store.TryOpen(variant));

        await PublishAsync(store, variant, image);
        await using var content = store.TryOpen(variant)!.Content;
        Assert.Equal(image, ReadAll(content));
    }

    [Fact]
    public async Task A_sweep_removes_the_least_recently_used_until_there_is_room()
    {
        var store = Store(limit: 10_500, touch: TimeSpan.Zero);
        var variants = Enumerable.Range(1, 12).Select(VariantOf).ToList();
        var start = DateTime.UtcNow.AddHours(-1);
        foreach (var (variant, i) in variants.Select((variant, i) => (variant, i)))
        {
            await PublishAsync(store, variant, Bytes(1000 - VariantFile.HeaderBytes));
            File.SetLastWriteTimeUtc(PathOf(variant), start.AddMinutes(i));
        }

        Assert.True(store.Contains(variants[0])); // Now the most recently used.
        var result = store.Sweep()!;

        // 12,000 bytes, and at most 9,450 may stay.
        Assert.Equal(new SweepResult(9, 9000, 3, 0), result);
        Assert.Equal([1, 2, 3], variants.Select((variant, i) => (variant, i)).Where(v => !File.Exists(PathOf(v.variant))).Select(v => v.i));
        Assert.Equal(0, store.Sweep()!.Removed); // Within the limit, nothing goes.
    }

    [Fact]
    public async Task A_file_that_is_being_read_is_not_removed()
    {
        var store = Store(limit: 0);
        var (variant, image) = (VariantOf(320), Bytes(200_000));
        await PublishAsync(store, variant, image);
        await using (var content = store.TryOpen(variant)!.Content)
        {
            var start = new byte[1000];
            content.ReadExactly(start);
            Assert.Equal(new SweepResult(1, image.Length + VariantFile.HeaderBytes, 0, 1), store.Sweep());
            Assert.True(store.Contains(variant)); // Still there for others, too.
            byte[] everything = [.. start, .. ReadAll(content)];
            Assert.Equal(image, everything);
        }

        Assert.Equal(1, store.Sweep()!.Removed);
        Assert.Empty(Files());
        Assert.Null(store.TryOpen(variant));
    }

    [Fact]
    public async Task Nothing_is_removed_under_the_lock_of_a_renderer()
    {
        var store = Store(limit: 0);
        var variant = VariantOf(320);
        await PublishAsync(store, variant, Bytes(100));
        var unfinished = Path.Combine(_folder.Path, "tmp", StoreLocks.StripeName(variant.Stripe));
        using (store.Locks.TryTake(variant.Stripe))
        {
            File.WriteAllText(unfinished, "half of an image");
            Assert.Equal(1, store.Sweep()!.InUse);
            Assert.True(File.Exists(unfinished));
        }

        // The lock is free, so whoever wrote that file is dead.
        Assert.Equal(1, store.Sweep()!.Removed);
        Assert.False(File.Exists(unfinished));
    }

    [Fact]
    public void Only_uploads_that_are_surely_abandoned_are_removed()
    {
        var store = Store();
        var (fresh, old) = (Path.Combine(_folder.Path, "tmp", "upload-1"), Path.Combine(_folder.Path, "tmp", "upload-2"));
        File.WriteAllText(fresh, "");
        File.WriteAllText(old, "");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddHours(-2));
        store.Sweep();
        Assert.True(File.Exists(fresh));
        Assert.False(File.Exists(old));
    }

    /// <summary>Many threads take, use and release the same lock. A plain counter shows whether two were ever inside together.</summary>
    [Fact]
    public async Task A_lock_has_one_holder()
    {
        var locks = new StoreLocks(Path.Combine(_folder.Path, "locks"));
        var (inside, total) = (0, 0);
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            for (var i = 0; i < 100; i++)
            {
                FileStream? taken;
                while ((taken = locks.TryTake(7)) is null)
                {
                    await Task.Delay(1);
                }

                using (taken)
                {
                    Assert.Equal(1, Interlocked.Increment(ref inside));
                    total++;
                    await Task.Yield();
                    Interlocked.Decrement(ref inside);
                }
            }
        })));
        Assert.Equal(400, total);

        using var first = locks.TryTake(7);
        using var other = locks.TryTake(8);
        Assert.NotNull(first);
        Assert.NotNull(other);
        Assert.Null(locks.TryTake(7));
    }

    [Fact]
    public void An_error_is_not_mistaken_for_a_lock_that_is_held()
    {
        var locks = new StoreLocks(Path.Combine(_folder.Path, "locks"));
        Assert.Throws<DirectoryNotFoundException>(() => locks.TryTake(Path.Combine("no", "such", "folder")));
    }

    public void Dispose() => _folder.Dispose();

    internal static Variant VariantOf(int width) => new(new string('a', 64), width, 100, Fit.Inside, 80, ImageFormat.Webp);

    internal static byte[] Bytes(int length)
    {
        var bytes = new byte[length];
        new Random(length).NextBytes(bytes);
        return bytes;
    }

    private static byte[] ReadAll(Stream stream)
    {
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    private static async Task PublishAsync(VariantStore store, Variant variant, byte[] image)
    {
        using var ours = store.Locks.TryTake(variant.Stripe);
        Assert.NotNull(ours);
        await store.PublishAsync(variant, image, CancellationToken.None);
    }

    private VariantStore Store(long limit = long.MaxValue, TimeSpan? touch = null) =>
        new(new PixelEdgeOptions { Store = _folder.Path, VariantBytes = limit, TouchInterval = touch ?? TimeSpan.FromMinutes(1) });

    private string PathOf(Variant variant) => Path.Combine(_folder.Path, "variants", variant.OriginalId[..2], variant.OriginalId, variant.FileName);

    private string[] Files() => Directory.GetFiles(Path.Combine(_folder.Path, "variants"), "*", SearchOption.AllDirectories);
}
