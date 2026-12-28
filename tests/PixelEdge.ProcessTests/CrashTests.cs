using System.Collections.Concurrent;
using System.Net;
using PixelEdge.Core;
using PixelEdge.Demo;
using PixelEdge.Tests;

namespace PixelEdge.ProcessTests;

/// <summary>The second guarantee: whatever is killed, and when, no client gets a broken image, and the others go on.</summary>
public sealed class CrashTests() : ServerGroup(3, ("MaxRenders", "2"))
{
    /// <summary>Kills the renderer at each of three moments: while it computes, with half a file written, and just before the rename.</summary>
    [Theory]
    [InlineData(PausePoint.Rendering)]
    [InlineData(PausePoint.HalfWritten)]
    [InlineData(PausePoint.BeforePublish)]
    public async Task When_the_renderer_dies_another_process_takes_over(PausePoint moment)
    {
        var id = await UploadQuartersAsync();
        Hold(moment);
        var requests = Enumerable.Range(0, 30).Select(i => (Server: Servers[i % 3], Task: TryGetAsync(Servers[i % 3], id))).ToList();
        await UntilWaitingAsync(30);
        await UntilAsync("a process is at the point", () => HeldAt(moment).Count == 1);

        var victim = ServerWith(HeldAt(moment)[0]);
        Assert.Equal(moment == PausePoint.Rendering ? 0 : 1, FilesIn("tmp").Length);
        Assert.Empty(FilesIn("variants")); // Nothing has the final name before it is complete.
        await victim.KillAsync();
        await UntilAsync("another process is at the point", () => HeldAt(moment).Count == 2);
        Release(moment);

        foreach (var (server, task) in requests)
        {
            var answer = await task;
            if (server == victim)
            {
                Assert.Null(answer); // The connection broke. That is an error for the client, not a short image.
                continue;
            }

            using var image = answer!.Decode();
            Assert.Equal((320, 213), (image.Width, image.Height));
            Pictures.AssertQuarters(image);
        }

        Assert.Equal(2, Renders().Count); // The one that was lost, and one more. Not one per process that waited.
        AssertEveryVariantIsWhole();
        Assert.Empty(FilesIn("tmp")); // The half file of the dead process was overwritten.
        Servers.Remove(victim);

        Task<Answer?> TryGetAsync(LocalServer server, string original) => TryAsync(() => GetAsync(server, original, "w=320&fmt=png"));
    }

    /// <summary>
    /// Clients keep asking for 40 variants while processes are killed and replaced at random moments. Each kill may cost the
    /// renders that were running in that process, at most two, and nothing else.
    /// </summary>
    [Fact]
    public async Task Kills_at_random_moments_never_show()
    {
        const int kills = 12;
        var ids = new List<string>();
        for (var i = 0; i < 4; i++)
        {
            ids.Add(await UploadQuartersAsync(900 + (i * 2), 600));
        }

        var variants = (from id in ids from width in new[] { 96, 128, 240, 320, 640 } from format in new[] { "png", "webp" } select (id, $"w={width}&fmt={format}")).ToArray();
        var random = new Random(8205);
        var servers = Servers.ToArray();
        var (good, broken, next) = (0, 0, -1);
        using var end = new CancellationTokenSource();
        var clients = Enumerable.Range(0, 12).Select(client => Task.Run(async () =>
        {
            while (!end.IsCancellationRequested)
            {
                var number = Interlocked.Increment(ref next);
                var (id, query) = variants[number / 15 % variants.Length]; // 15 requests for each, then the next one.
                var answer = await TryAsync(() => GetAsync(Volatile.Read(ref servers[(client + number) % 3]), id, query));
                if (answer is null)
                {
                    Interlocked.Increment(ref broken);
                    await Task.Delay(20);
                }
                else
                {
                    using var image = answer.Decode();
                    Interlocked.Increment(ref good);
                }
            }
        })).ToList();

        for (var i = 0; i < kills; i++)
        {
            // Wait for progress, not for time: a new render or, when all are made, more answers.
            var (renders, answers) = (Renders().Count, Volatile.Read(ref good));
            await UntilAsync("something has happened", () => Renders().Count > renders || Volatile.Read(ref good) > answers + 100);
            await Task.Delay(random.Next(60));
            var victim = i % 3;
            await servers[victim].KillAsync();
            var replacement = await StartAsync();
            Servers.Add(replacement);
            Volatile.Write(ref servers[victim], replacement);
        }

        await UntilAsync("all variants are there", () => FilesIn("variants").Length == variants.Length);
        await end.CancelAsync();
        await Task.WhenAll(clients);

        AssertEveryVariantIsWhole();
        Assert.True(good > 0 && broken > 0, $"{good} answers, {broken} broken connections."); // Kills did hit requests.
        Assert.InRange(Renders().Count, variants.Length, variants.Length + (kills * 2));
        Assert.True(FilesIn("tmp").Length <= kills * 2);
    }

    private static async Task<Answer?> TryAsync(Func<Task<Answer>> request)
    {
        try
        {
            return await request();
        }
        catch (Exception e) when (e is HttpRequestException or IOException)
        {
            return null;
        }
    }
}
