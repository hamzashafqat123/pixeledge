using System.Diagnostics;
using PixelEdge.Core;

namespace PixelEdge.Server;

/// <summary>Keeps the store near its size limit: regularly, and soon after this process has added a tenth of the limit.</summary>
public sealed class Sweeper(VariantStore store, PixelEdgeOptions options, ILogger<Sweeper> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var tick = TimeSpan.FromTicks(Math.Min(options.SweepInterval.Ticks, TimeSpan.TicksPerSecond));
        var sinceLast = Stopwatch.StartNew();
        var isFirst = true;
        while (!stoppingToken.IsCancellationRequested)
        {
            if (isFirst || sinceLast.Elapsed >= options.SweepInterval || store.WrittenSinceSweep > options.VariantBytes / 10)
            {
                isFirst = false;
                sinceLast.Restart();
                await SweepAsync(stoppingToken);
            }

            await Task.Delay(tick, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task SweepAsync(CancellationToken stop)
    {
        try
        {
            if (await Task.Run(() => store.Sweep(stop), stop) is { Removed: > 0 } result)
            {
                log.LogInformation(
                    "Removed {Removed} variants, {InUse} were in use, {Bytes} bytes in {Files} files remain.",
                    result.Removed, result.InUse, result.Bytes, result.Files);
            }
        }
        catch (OperationCanceledException)
        {
            // The server is stopping.
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log.LogWarning(e, "The store could not be swept. The next sweep tries again.");
        }
    }
}
