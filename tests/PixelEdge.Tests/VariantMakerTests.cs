using System.Collections.Concurrent;
using System.Diagnostics;
using PixelEdge.Core;

namespace PixelEdge.Tests;

/// <summary>
/// The coordination with a fake image library that waits when it is told to. Two makers on one store behave like two
/// processes: they share nothing but the files.
/// </summary>
public sealed class VariantMakerTests : IDisposable
{
    private readonly TemporaryFolder _folder = new();
    private readonly FakeCodec _codec = new();
    private readonly Original _original = new(new string('a', 64), "unused", new ImageFacts(ImageFormat.Jpeg, 4000, 3000, false));

    [Fact]
    public async Task Everyone_who_asks_during_a_render_shares_it()
    {
        var (first, second) = (Maker(), Maker());
        _codec.Hold();
        var callers = Enumerable.Range(0, 60).Select(i => Task.Run(() => GetAsync(i % 2 == 0 ? first : second, 320))).ToList();
        await UntilAsync(() => first.Stats.Waiting + second.Stats.Waiting == 60);
        _codec.Release();
        var answers = await Task.WhenAll(callers);
        Assert.Equal(1, _codec.RendersOf(320));
        Assert.Single(answers.Select(answer => answer.Tag).Distinct());
        Assert.Equal(1, answers.Count(answer => answer.Via == Via.Render && answer.InMemory));
        Assert.Equal(Via.Hit, (await GetAsync(second, 320)).Via);
    }

    /// <summary>Requests without any barrier, so that some come just as a render ends. That is where a second look at the store matters.</summary>
    [Fact]
    public async Task Requests_at_any_moment_never_cause_a_second_render()
    {
        VariantMaker[] makers = [Maker(), Maker(), Maker()];
        await Parallel.ForEachAsync(Enumerable.Range(0, 3000), new ParallelOptions { MaxDegreeOfParallelism = 12 }, async (i, _) =>
        {
            var width = 1 + (i / 30);
            Assert.Equal(VariantFile.TagOf(FakeCodec.ImageOf(width)), (await GetAsync(makers[i % 3], width)).Tag);
        });
        Assert.All(Enumerable.Range(1, 100), width => Assert.Equal(1, _codec.RendersOf(width)));
    }

    [Fact]
    public async Task Work_that_nobody_waits_for_any_more_is_not_started()
    {
        var maker = Maker(renders: 1);
        _codec.Hold();
        var running = GetAsync(maker, 1);
        await UntilAsync(() => _codec.RendersOf(1) == 1);

        using var leaves = new CancellationTokenSource();
        var alone = GetAsync(maker, 2, leaves.Token);
        var together = GetAsync(maker, 3, leaves.Token);
        var stays = GetAsync(maker, 3);
        await UntilAsync(() => maker.Stats is { Admitted: 3, Waiting: 4 });
        await leaves.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => alone);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => together);
        await UntilAsync(() => maker.Stats.Admitted == 2); // Its place in the queue is free again.

        _codec.Release();
        await running;
        await stays;
        Assert.Equal((0, 1), (_codec.RendersOf(2), _codec.RendersOf(3)));

        await GetAsync(maker, 2); // Asked for again, it is made.
        Assert.Equal(1, _codec.RendersOf(2));
    }

    [Fact]
    public async Task A_render_that_has_begun_is_finished_for_the_next_visitor()
    {
        var maker = Maker();
        _codec.Hold();
        using var leaves = new CancellationTokenSource();
        var only = GetAsync(maker, 1, leaves.Token);
        await UntilAsync(() => _codec.RendersOf(1) == 1);
        await leaves.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => only);
        _codec.Release();
        await UntilAsync(() => maker.Stats.Admitted == 0);
        Assert.Equal(Via.Hit, (await GetAsync(maker, 1)).Via);
        Assert.Equal(1, _codec.RendersOf(1));
    }

    [Fact]
    public async Task A_full_queue_refuses_new_work_but_not_what_it_already_does()
    {
        var maker = Maker(renders: 1, queue: 2);
        await GetAsync(maker, 9);
        _codec.Hold();
        var accepted = new[] { 1, 2, 3 }.Select(width => GetAsync(maker, width)).ToList();
        await UntilAsync(() => maker.Stats is { Admitted: 3, Running: 1 });
        await Assert.ThrowsAsync<BusyException>(() => GetAsync(maker, 4).WaitAsync(TimeSpan.FromMinutes(1))); // At once, not after waiting.
        accepted.Add(GetAsync(maker, 3)); // Joins.
        Assert.Equal(Via.Hit, (await GetAsync(maker, 9)).Via);
        Assert.Equal((1, 1), (maker.Stats.Running, maker.Stats.Refused));

        _codec.Release();
        await Task.WhenAll(accepted);
        await GetAsync(maker, 4);
        Assert.Equal(1, _codec.MostAtOnce);
    }

    [Fact]
    public async Task A_failure_reaches_all_who_wait_and_the_next_request_tries_again()
    {
        var maker = Maker();
        _codec.Hold();
        _codec.Failure = new ImageRejectedException(Rejection.NotRenderable, "broken");
        var callers = Enumerable.Range(0, 5).Select(_ => GetAsync(maker, 1)).ToList();
        await UntilAsync(() => maker.Stats.Waiting == 5);
        _codec.Release();
        foreach (var caller in callers)
        {
            await Assert.ThrowsAsync<ImageRejectedException>(() => caller);
        }

        Assert.Equal(1, _codec.RendersOf(1));
        _codec.Failure = null;
        Assert.Equal(Via.Render, (await GetAsync(maker, 1)).Via);
    }

    [Fact]
    public async Task A_render_that_takes_too_long_is_stopped_and_frees_the_lock()
    {
        var (slow, other) = (Maker(limit: TimeSpan.FromMilliseconds(200), patience: TimeSpan.FromSeconds(30)), Maker());
        _codec.Hold();
        await Assert.ThrowsAsync<BusyException>(() => GetAsync(slow, 1));
        await UntilAsync(() => slow.Stats is { Admitted: 0, Running: 0 });
        _codec.Release();
        Assert.Equal(Via.Render, (await GetAsync(other, 1)).Via);
    }

    [Fact]
    public async Task A_slow_holder_is_not_mistaken_for_a_dead_one()
    {
        var (holder, impatient) = (Maker(), Maker(patience: TimeSpan.FromMilliseconds(300)));
        _codec.Hold();
        var slow = GetAsync(holder, 1);
        await UntilAsync(() => _codec.RendersOf(1) == 1);
        await Assert.ThrowsAsync<BusyException>(() => GetAsync(impatient, 1));
        await UntilAsync(() => impatient.Stats.Admitted == 0);
        _codec.Release();
        await slow;
        Assert.Equal(Via.Hit, (await GetAsync(impatient, 1)).Via);
        Assert.Equal(1, _codec.RendersOf(1));
    }

    [Fact]
    public async Task An_image_that_cannot_be_stored_is_still_delivered()
    {
        var failures = new ConcurrentQueue<Exception>();
        var maker = Maker(onFailure: failures.Enqueue);
        File.WriteAllText(Path.Combine(_folder.Path, "variants", "aa"), "a file where a folder is needed");
        Assert.Equal(VariantFile.TagOf(FakeCodec.ImageOf(1)), (await GetAsync(maker, 1)).Tag);
        Assert.Single(failures);
    }

    public void Dispose()
    {
        _codec.Release();
        _folder.Dispose();
    }

    private static async Task UntilAsync(Func<bool> holds)
    {
        var clock = Stopwatch.StartNew();
        while (!holds())
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(120), "Gave up waiting.");
            await Task.Delay(5);
        }
    }

    private async Task<(string Tag, Via Via, bool InMemory)> GetAsync(VariantMaker maker, int width, CancellationToken stop = default)
    {
        var (image, via) = await maker.GetAsync(_original, StoreTests.VariantOf(width), stop);
        await using var content = image.Content;
        using var copy = new MemoryStream();
        await content.CopyToAsync(copy, CancellationToken.None);
        Assert.Equal(image.Tag, VariantFile.TagOf(copy.ToArray()));
        return (image.Tag, via, content is MemoryStream);
    }

    private VariantMaker Maker(int renders = 4, int queue = 500, TimeSpan? limit = null, TimeSpan? patience = null, Action<Exception>? onFailure = null)
    {
        var options = new PixelEdgeOptions
        {
            Store = _folder.Path,
            RenderTimeout = limit ?? TimeSpan.FromMinutes(10),
            WaitLimit = patience ?? TimeSpan.FromMinutes(10),
        };
        return new VariantMaker(new VariantStore(options), _codec, new WorkGate(renders, queue), options, onFailure);
    }

    private sealed class FakeCodec : IImageCodec
    {
        private readonly ConcurrentDictionary<int, int> _renders = new();
        private readonly ManualResetEventSlim _open = new(initialState: true);
        private int _now;
        private int _most;

        public Exception? Failure { get; set; }

        public int MostAtOnce => _most;

        public static byte[] ImageOf(int width) => StoreTests.Bytes(1000 + width);

        public int RendersOf(int width) => _renders.GetValueOrDefault(width);

        public void Hold() => _open.Reset();

        public void Release() => _open.Set();

        public ImageFacts Inspect(string path) => throw new NotSupportedException();

        public void Verify(string path, CancellationToken stop) => throw new NotSupportedException();

        public byte[] Render(Original original, Variant variant, CancellationToken stop)
        {
            _renders.AddOrUpdate(variant.Width, 1, (_, count) => count + 1);
            var now = Interlocked.Increment(ref _now);
            InterlockedMax(now);
            try
            {
                _open.Wait(stop);
                return Failure is null ? ImageOf(variant.Width) : throw Failure;
            }
            finally
            {
                Interlocked.Decrement(ref _now);
            }
        }

        private void InterlockedMax(int value)
        {
            int seen;
            while (value > (seen = Volatile.Read(ref _most)) && Interlocked.CompareExchange(ref _most, value, seen) != seen)
            {
            }
        }
    }
}
