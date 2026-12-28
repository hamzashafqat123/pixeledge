namespace PixelEdge.Core;

/// <summary>Limits how much decoding and encoding this process does at once, and how much may wait for it.</summary>
public sealed class WorkGate(int slots, int queue) : IDisposable
{
    private readonly SemaphoreSlim _slots = new(slots);
    private readonly object _gate = new();
    private int _admitted;
    private int _running;

    /// <summary>Work that has a place: running, queued, or waiting for another process.</summary>
    public int Admitted => Volatile.Read(ref _admitted);

    public int Running => Volatile.Read(ref _running);

    /// <summary>Takes a place or throws. It never waits, so the number of waiting requests cannot grow without limit.</summary>
    public IDisposable Admit()
    {
        lock (_gate)
        {
            if (_admitted >= slots + queue)
            {
                throw new BusyException("Too many images are waiting to be made.");
            }

            _admitted++;
            return new Release(() =>
            {
                lock (_gate)
                {
                    _admitted--;
                }
            });
        }
    }

    public async Task<IDisposable> EnterAsync(CancellationToken stop)
    {
        await _slots.WaitAsync(stop);
        Interlocked.Increment(ref _running);
        return new Release(() =>
        {
            Interlocked.Decrement(ref _running);
            _slots.Release();
        });
    }

    public void Dispose() => _slots.Dispose();

    private sealed class Release(Action action) : IDisposable
    {
        private Action? _action = action;

        public void Dispose() => Interlocked.Exchange(ref _action, null)?.Invoke();
    }
}
