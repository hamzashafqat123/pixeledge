namespace PixelEdge.Core;

public enum Via
{
    /// <summary>It was in the store.</summary>
    Hit,

    /// <summary>It was made for this request.</summary>
    Render,

    /// <summary>This request waited for work that was already going on, here or in another process.</summary>
    Join,
}

/// <summary>
/// The rule of the whole service: a variant is rendered once. Inside a process, requests for one variant share a flight.
/// Between processes, a flight needs the variant's lock, and looks in the store again after it got it.
/// </summary>
public sealed class VariantMaker(VariantStore store, IImageCodec codec, WorkGate gate, PixelEdgeOptions options, Action<Exception>? onStoreFailure = null)
{
    private readonly Dictionary<Variant, Flight> _flights = [];
    private long _hits;
    private long _renders;
    private long _refused;
    private int _waiting;

    public MakerStats Stats => new(
        Interlocked.Read(ref _hits), Interlocked.Read(ref _renders), Interlocked.Read(ref _refused), Volatile.Read(ref _waiting), gate.Admitted, gate.Running);

    public async Task<(StoredImage Image, Via Via)> GetAsync(Original original, Variant variant, CancellationToken caller)
    {
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(caller);
        patience.CancelAfter(options.WaitLimit);
        var via = Via.Hit;
        while (true)
        {
            if (store.TryOpen(variant) is { } stored)
            {
                Interlocked.Increment(ref _hits);
                return (stored, via);
            }

            var flight = Join(original, variant, out var started);
            via = started ? Via.Render : Via.Join;
            byte[]? image;
            Interlocked.Increment(ref _waiting);
            try
            {
                image = await flight.Work.WaitAsync(patience.Token);
            }
            catch (OperationCanceledException) when (!caller.IsCancellationRequested)
            {
                Interlocked.Increment(ref _refused);
                throw new BusyException("The image was not ready in time.");
            }
            finally
            {
                Interlocked.Decrement(ref _waiting);
                Leave(flight);
            }

            if (image is not null)
            {
                return (new StoredImage(VariantFile.TagOf(image), new MemoryStream(image, writable: false)), via);
            }

            // Another process has made it. Read it from the store, or start again if it has been evicted meanwhile.
            via = Via.Join;
        }
    }

    private Flight Join(Original original, Variant variant, out bool started)
    {
        lock (_flights)
        {
            started = !_flights.TryGetValue(variant, out var flight);
            if (started)
            {
                IDisposable place;
                try
                {
                    place = gate.Admit();
                }
                catch (BusyException)
                {
                    Interlocked.Increment(ref _refused);
                    throw;
                }

                flight = new Flight(variant);
                _flights.Add(variant, flight);
                flight.Work = Task.Run(() => FlyAsync(flight, original, place));
            }

            flight!.Callers++;
            return flight;
        }
    }

    /// <summary>When the last caller leaves, work that has not begun is dropped. A render that has begun is finished and stored.</summary>
    private void Leave(Flight flight)
    {
        lock (_flights)
        {
            if (--flight.Callers == 0 && !flight.Begun)
            {
                Forget(flight);
                flight.Stop.Cancel();
            }
        }
    }

    private async Task<byte[]?> FlyAsync(Flight flight, Original original, IDisposable place)
    {
        try
        {
            using (place)
            {
                using var ours = await LockAsync(flight);
                if (ours is null || store.Contains(flight.Variant))
                {
                    return null; // Made by someone else while we were waiting.
                }

                using var slot = await gate.EnterAsync(flight.Stop.Token);
                Begin(flight);
                var image = await RenderAsync(original, flight.Variant);
                try
                {
                    await store.PublishAsync(flight.Variant, image, CancellationToken.None);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    onStoreFailure?.Invoke(e); // A full disk, for example. The picture itself is fine, so the callers get it.
                }

                return image;
            }
        }
        finally
        {
            // After publishing: a request that comes now finds the variant in the store.
            lock (_flights)
            {
                Forget(flight);
            }
        }
    }

    /// <summary>Waits for the lock, or returns null as soon as the variant is there. A dead holder frees it, a slow one does not.</summary>
    private async Task<FileStream?> LockAsync(Flight flight)
    {
        for (var pause = 10; ; pause = Math.Min(pause * 2, 100))
        {
            if (store.Locks.TryTake(flight.Variant.Stripe) is { } taken)
            {
                return taken;
            }

            if (store.Contains(flight.Variant))
            {
                return null;
            }

            await Task.Delay(Random.Shared.Next(pause / 2, pause + 1), flight.Stop.Token);
        }
    }

    private void Begin(Flight flight)
    {
        lock (_flights)
        {
            flight.Stop.Token.ThrowIfCancellationRequested();
            flight.Begun = true;
        }

        Interlocked.Increment(ref _renders);
    }

    private async Task<byte[]> RenderAsync(Original original, Variant variant)
    {
        using var limit = new CancellationTokenSource(options.RenderTimeout);
        try
        {
            // Not WaitAsync: the lock and the slot stay taken until the library has really stopped.
            return await Task.Run(() => codec.Render(original, variant, limit.Token));
        }
        catch (OperationCanceledException)
        {
            throw new BusyException("The image took too long to make.");
        }
    }

    private void Forget(Flight flight)
    {
        if (_flights.TryGetValue(flight.Variant, out var current) && current == flight)
        {
            _flights.Remove(flight.Variant);
        }
    }

    private sealed class Flight(Variant variant)
    {
        public Variant Variant { get; } = variant;

        public CancellationTokenSource Stop { get; } = new();

        public Task<byte[]?> Work { get; set; } = Task.FromResult<byte[]?>(null);

        public int Callers { get; set; }

        public bool Begun { get; set; }
    }
}

public sealed record MakerStats(long Hits, long Renders, long Refused, int Waiting, int Admitted, int Running);
