using System.Diagnostics;
using System.Text.Json;
using PixelEdge.Core;

namespace PixelEdge.Server;

public sealed record Sample(string Name, string Id, int Width, int Height, long Bytes);

public sealed record NodeShare(string Node, int Requests, long Renders);

public sealed record BurstReply(string Variant, string Path, int Requests, int Answered, int DifferentAnswers, long Renders, double Milliseconds, IReadOnlyList<NodeShare> Nodes);

/// <summary>
/// The demo page and what it needs. It signs URLs for anyone, which defeats the purpose of signing, so it is off unless
/// the setting Demo is on.
/// </summary>
public static class DemoEndpoints
{
    private const int BurstSize = 300;

    public static async Task MapDemoAsync(this WebApplication app)
    {
        var settings = app.Services.GetRequiredService<ServerSettings>();
        var samples = await SamplesAsync(app.Services.GetRequiredService<OriginalStore>(), app.Services.GetRequiredService<PixelEdgeOptions>().Store);
        var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromMinutes(2) };
        var oneBurst = new SemaphoreSlim(1);
        app.Lifetime.ApplicationStopped.Register(http.Dispose);

        using var reader = new StreamReader(typeof(DemoEndpoints).Assembly.GetManifestResourceStream("index.html")!);
        var page = await reader.ReadToEndAsync();
        app.MapGet("/", () => Results.Content(page, "text/html; charset=utf-8")).ExcludeFromDescription();

        var demo = app.MapGroup("/demo").WithTags("Demo only");
        demo.MapGet("/samples", () => samples);
        demo.MapGet("/sign/{id}", (string id, HttpRequest request, UrlSigner signer) =>
            Results.Text(signer.PathFor(id, [.. request.Query.Select(p => (p.Key, p.Value.ToString()))])));
        demo.MapPost("/burst", async (HttpContext context, UrlSigner signer, OriginalStore originals, VariantStore store) =>
        {
            await oneBurst.WaitAsync(context.RequestAborted);
            try
            {
                return await BurstAsync(Servers(settings, context), samples, signer, originals, store, http);
            }
            finally
            {
                oneBurst.Release();
            }
        });
    }

    private static Uri[] Servers(ServerSettings settings, HttpContext context)
    {
        var self = new Uri($"http://127.0.0.1:{context.Connection.LocalPort}");
        return [self, .. settings.DemoPeers.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(peer => new Uri(peer))];
    }

    /// <summary>Asks all servers at once for a variant that nobody has made yet.</summary>
    private static async Task<BurstReply> BurstAsync(
        Uri[] servers, IReadOnlyList<Sample> samples, UrlSigner signer, OriginalStore originals, VariantStore store, HttpClient http)
    {
        string path;
        Variant variant;
        do
        {
            var sample = samples[Random.Shared.Next(samples.Count)];
            (string, string)[] parameters =
                [("w", "1200"), ("h", $"{Random.Shared.Next(400, 1200)}"), ("fit", "cover"), ("q", $"{Random.Shared.Next(8, 19) * 5}"), ("fmt", "webp")];
            path = signer.PathFor(sample.Id, parameters);
            variant = Variant.Resolve(
                ImageRequest.Parse(parameters.Select(p => KeyValuePair.Create(p.Item1, p.Item2))),
                await originals.FindAsync(sample.Id, CancellationToken.None),
                ImageFormat.Webp);
        }
        while (store.Contains(variant));

        var before = await RendersAsync(servers, http);
        var clock = Stopwatch.StartNew();
        var answers = await Task.WhenAll(Enumerable.Range(0, BurstSize).Select(i => AskAsync(new Uri(servers[i % servers.Length], path), http)));
        clock.Stop();
        var after = await RendersAsync(servers, http);
        var nodes = after.Select((node, i) => new NodeShare(
            node.Node, answers.Where((_, request) => request % servers.Length == i).Count(answer => answer is not null), node.Renders - before[i].Renders)).ToList();
        return new BurstReply(
            variant.FileName, path, BurstSize, answers.Count(answer => answer is not null), answers.Where(answer => answer is not null).Distinct().Count(),
            nodes.Sum(node => node.Renders), clock.Elapsed.TotalMilliseconds, nodes);
    }

    private static async Task<string?> AskAsync(Uri url, HttpClient http)
    {
        try
        {
            using var response = await http.GetAsync(url);
            return response.IsSuccessStatusCode ? VariantFile.TagOf(await response.Content.ReadAsByteArrayAsync()) : null;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            return null;
        }
    }

    private static Task<(string Node, long Renders)[]> RendersAsync(Uri[] servers, HttpClient http) => Task.WhenAll(servers.Select(async server =>
    {
        var status = (await http.GetFromJsonAsync<StatusReply>(new Uri(server, "/status")))!;
        return (status.Node, status.Stats.Renders);
    }));

    /// <summary>Computing the pictures takes a few seconds, so the list is kept in the store.</summary>
    private static async Task<IReadOnlyList<Sample>> SamplesAsync(OriginalStore originals, string store)
    {
        var list = Path.Combine(store, "samples.json");
        try
        {
            return JsonSerializer.Deserialize<List<Sample>>(await File.ReadAllTextAsync(list))!;
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
            // First start.
        }

        var samples = new List<Sample>();
        foreach (var (name, make) in SampleImages.All)
        {
            var bytes = make();
            var (original, _) = await originals.AddAsync(new MemoryStream(bytes), null, CancellationToken.None);
            samples.Add(new Sample(name, original.Id, original.Facts.Width, original.Facts.Height, bytes.Length));
        }

        await File.WriteAllTextAsync(list, JsonSerializer.Serialize(samples));
        return samples;
    }
}
