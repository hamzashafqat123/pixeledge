using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using NetVips;
using PixelEdge.Core;
using PixelEdge.Server;

namespace PixelEdge.Demo;

/// <summary>Measures servers that it starts itself, on free ports and with a new store. Run it with nothing else going on.</summary>
public static class Benchmark
{
    private const string Key = "the key of the benchmark";
    private static readonly UrlSigner Signer = new(Key);
    private static readonly HttpClient Http = new(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromMinutes(5) };

    public static async Task RunAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"pixeledge-bench-{Guid.NewGuid():n}");
        try
        {
            var photo = SampleImages.All.First().Make();
            using (var picture = Image.NewFromBuffer(photo))
            {
                Console.WriteLine($"Original: {picture.Width} x {picture.Height} JPEG, {photo.Length / 1024:n0} KB. {Environment.ProcessorCount} hardware threads.");
            }

            await ColdAndWarmAsync(Path.Combine(folder, "speed"), photo);
            await StampedeAsync(Path.Combine(folder, "stampede"), photo);
            await MemoryAsync(folder);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static async Task ColdAndWarmAsync(string store, byte[] photo)
    {
        await using var server = await StartAsync(store);
        var id = await UploadAsync(server, photo);
        await GetAsync(server, id, "w=16"); // The first request also loads code. It is not part of the measurement.

        Console.WriteLine();
        Console.WriteLine("Cold: one client, each request makes a new variant (20 per row)");
        foreach (var format in new[] { "jpeg", "webp", "png" })
        {
            foreach (var width in new[] { 320, 1200 })
            {
                var (times, bytes) = (new List<double>(), 0L);
                for (var i = 0; i < 20; i++)
                {
                    var clock = Stopwatch.StartNew();
                    bytes += await GetAsync(server, id, $"w={width}&h={(width / 2) + i}&fit=cover&fmt={format}", expectedVia: "render");
                    times.Add(clock.Elapsed.TotalMilliseconds);
                }

                Report($"{format} {width} px wide, {bytes / 20 / 1024} KB", times);
            }
        }

        Console.WriteLine();
        Console.WriteLine("Warm: 16 clients, one variant, 5 seconds after 2 seconds of warm-up");
        const string query = "w=640&fmt=webp";
        await GetAsync(server, id, query);
        var size = await GetAsync(server, id, query, expectedVia: "hit");
        using var first = await Http.GetAsync(new Uri(server.Url, PathOf(id, query)));
        await WarmAsync($"200 with {size / 1024} KB", server, id, query, null, HttpStatusCode.OK);
        await WarmAsync("304 without a body", server, id, query, first.Headers.ETag, HttpStatusCode.NotModified);
    }

    private static async Task WarmAsync(string name, LocalServer server, string id, string query, EntityTagHeaderValue? known, HttpStatusCode expected)
    {
        var url = new Uri(server.Url, PathOf(id, query));
        async Task<List<double>> LoadAsync(TimeSpan duration)
        {
            var end = Stopwatch.StartNew();
            var clients = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(async () =>
            {
                var times = new List<double>();
                while (end.Elapsed < duration)
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    if (known is not null)
                    {
                        request.Headers.IfNoneMatch.Add(known);
                    }

                    var clock = Stopwatch.StartNew();
                    using var response = await Http.SendAsync(request);
                    if (response.StatusCode != expected)
                    {
                        throw new InvalidOperationException($"Expected {expected}, got {response.StatusCode}.");
                    }

                    times.Add(clock.Elapsed.TotalMilliseconds);
                }

                return times;
            })));
            return [.. clients.SelectMany(times => times)];
        }

        await LoadAsync(TimeSpan.FromSeconds(2));
        var measured = await LoadAsync(TimeSpan.FromSeconds(5));
        Report($"{name}, {measured.Count / 5.0:n0} per second", measured);
    }

    private static async Task StampedeAsync(string store, byte[] photo)
    {
        await using var a = await StartAsync(store);
        await using var b = await StartAsync(store);
        await using var c = await StartAsync(store);
        LocalServer[] servers = [a, b, c];
        var id = await UploadAsync(a, photo);
        await Task.WhenAll(servers.Select((server, i) => GetAsync(server, id, $"w={16 * (i + 1)}")));

        async Task<long> RendersAsync() => (await Task.WhenAll(servers.Select(server => server.StatusAsync()))).Sum(status => status.Stats.Renders);
        var (times, most) = (new List<double>(), 0L);
        for (var round = 0; round < 10; round++)
        {
            var before = await RendersAsync();
            var clock = Stopwatch.StartNew();
            await Task.WhenAll(Enumerable.Range(0, 300).Select(i => GetAsync(servers[i % 3], id, $"w=1200&h={600 + round}&fit=cover&fmt=webp")));
            times.Add(clock.Elapsed.TotalMilliseconds);
            most = Math.Max(most, await RendersAsync() - before);
        }

        Console.WriteLine();
        Console.WriteLine($"Stampede: 300 requests at once to three processes for one new variant, 10 rounds. Most renders in a round: {most}");
        Report("last answer after", times);
    }

    /// <summary>A new process per row, because only the peak of its whole life can be read.</summary>
    private static async Task MemoryAsync(string folder)
    {
        using var noise = Image.Gaussnoise(6000, 4000, sigma: 12, mean: 128).Cast(Enums.BandFormat.Uchar);
        using var colour = noise.Bandjoin(noise.Rot180(), noise.Flip(Enums.Direction.Vertical)).Copy(interpretation: Enums.Interpretation.Srgb);
        Console.WriteLine();
        Console.WriteLine("Peak memory of the process (working set), 24-megapixel original, 8 variants of 1200 px width as WebP");
        foreach (var (name, bytes) in new[] { ("baseline JPEG", colour.JpegsaveBuffer(q: 80)), ("progressive JPEG", colour.JpegsaveBuffer(q: 80, interlace: true)) })
        {
            foreach (var renders in new[] { 0, 1, 2, 4 })
            {
                await using var server = await StartAsync(Path.Combine(folder, $"memory-{name[0]}-{renders}"), ("MaxRenders", $"{Math.Max(1, renders)}"));
                var clock = Stopwatch.StartNew();
                if (renders == 0)
                {
                    await server.StatusAsync();
                    Console.WriteLine($"  {name}, idle: {server.PeakMemory() / 1024 / 1024} MB");
                    continue;
                }

                var id = await UploadAsync(server, bytes);
                var upload = server.PeakMemory();
                clock.Restart();
                await Task.WhenAll(Enumerable.Range(0, 8).Select(i => GetAsync(server, id, $"w=1200&h={700 + i}&fit=cover&fmt=webp")));
                Console.WriteLine(
                    $"  {name} ({bytes.Length / 1024 / 1024} MB), {renders} at once: {server.PeakMemory() / 1024 / 1024} MB, all done after {clock.Elapsed.TotalSeconds:n1} s (after the upload: {upload / 1024 / 1024} MB)");
            }
        }
    }

    private static Task<LocalServer> StartAsync(string store, params (string, string)[] more) => LocalServer.StartAsync(
        [("ListenUrl", "http://127.0.0.1:0"), ("Store", store), ("SigningKey", Key), ("UploadKey", Key), ("RenderTimeout", "00:05:00"), ("WaitLimit", "00:05:00"), .. more]);

    private static async Task<string> UploadAsync(LocalServer server, byte[] image)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(server.Url, "/originals")) { Content = new ByteArrayContent(image) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Key);
        using var response = await Http.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<UploadReply>())!.Id;
    }

    private static string PathOf(string id, string query) => Signer.PathFor(id, [.. query.Split('&').Select(p => p.Split('=')).Select(p => (p[0], p[1]))]);

    private static async Task<int> GetAsync(LocalServer server, string id, string query, string? expectedVia = null)
    {
        using var response = await Http.GetAsync(new Uri(server.Url, PathOf(id, query)));
        response.EnsureSuccessStatusCode();
        var via = response.Headers.GetValues(ImageEndpoints.ViaHeader).Single();
        return expectedVia is null || via == expectedVia
            ? (await response.Content.ReadAsByteArrayAsync()).Length
            : throw new InvalidOperationException($"Expected {expectedVia}, got {via}.");
    }

    private static void Report(string name, List<double> times)
    {
        times.Sort();
        Console.WriteLine($"  {name}: median {times[times.Count / 2]:n1} ms, 99th percentile {times[(int)Math.Ceiling(times.Count * 0.99) - 1]:n1} ms, worst {times[^1]:n1} ms");
    }
}
