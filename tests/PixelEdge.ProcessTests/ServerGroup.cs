using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using NetVips;
using PixelEdge.Core;
using PixelEdge.Demo;
using PixelEdge.Server;
using PixelEdge.Tests;

namespace PixelEdge.ProcessTests;

/// <summary>
/// Real server processes on one store, and real sockets. Time limits are long, so a machine that stalls does not fail a
/// test. Where two things must overlap, a file holds the servers at a known point until the test lets them go.
/// </summary>
public abstract class ServerGroup : IAsyncLifetime
{
    protected const string UploadKey = "upload key of the tests";
    private const string SigningKey = "signing key of the tests";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(180);

    private readonly TemporaryFolder _folder = new();
    private readonly (string Name, string Value)[] _settings;
    private readonly int _count;

    protected ServerGroup(int count, params (string Name, string Value)[] settings) => (_count, _settings) = (count, settings);

    protected List<LocalServer> Servers { get; } = [];

    protected UrlSigner Signer { get; } = new(SigningKey);

    protected HttpClient Http { get; } = new(new SocketsHttpHandler { UseProxy = false, MaxConnectionsPerServer = 400 }) { Timeout = TimeSpan.FromMinutes(5) };

    protected string Store => Path.Combine(_folder.Path, "store");

    private string Marks => Path.Combine(_folder.Path, "marks");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Marks);
        for (var i = 0; i < _count; i++)
        {
            Servers.Add(await StartAsync());
        }
    }

    public async Task DisposeAsync()
    {
        Http.Dispose();
        foreach (var server in Servers)
        {
            await server.DisposeAsync();
        }

        _folder.Dispose();
    }

    protected Task<LocalServer> StartAsync(params (string Name, string Value)[] more) => LocalServer.StartAsync(
    [
        ("ListenUrl", "http://127.0.0.1:0"), ("Store", Store), ("TestFolder", Marks), ("SigningKey", SigningKey), ("UploadKey", UploadKey),
        ("RenderTimeout", "00:10:00"), ("WaitLimit", "00:10:00"), ("MaxQueue", "1000"), .. _settings, .. more,
    ]);

    protected async Task<HttpResponseMessage> UploadAsync(byte[] image, string? type = null, string key = UploadKey, HttpContent? content = null)
    {
        content ??= new ByteArrayContent(image);
        content.Headers.ContentType = type is null ? null : new(type);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(Servers[0].Url, "/originals")) { Content = content };
        request.Headers.Authorization = new("Bearer", key);
        return await Http.SendAsync(request);
    }

    /// <summary>A picture of four coloured quarters. Different sizes give different ids.</summary>
    protected async Task<string> UploadQuartersAsync(int width = 900, int height = 600)
    {
        using var picture = Pictures.Quarters(width, height);
        using var response = await UploadAsync(picture.PngsaveBuffer());
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<UploadReply>())!.Id;
    }

    protected Uri UrlOf(LocalServer server, string id, string query) =>
        new(server.Url, Signer.PathFor(id, [.. query.Split('&', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=')).Select(p => (p[0], p[1]))]));

    /// <summary>
    /// Reads an image as a careful client would. If the answer is a success, its bytes must have the hash that the ETag
    /// names. The ETag was computed before anything was written, so this finds a missing or a changed byte.
    /// </summary>
    protected async Task<Answer> GetAsync(LocalServer server, string id, string query)
    {
        using var response = await Http.GetAsync(UrlOf(server, id, query));
        var body = await response.Content.ReadAsByteArrayAsync();
        if (response.IsSuccessStatusCode)
        {
            Assert.Equal(body.Length, response.Content.Headers.ContentLength);
            Assert.Equal($"\"{VariantFile.TagOf(body)}\"", response.Headers.ETag?.Tag);
        }

        return new Answer(response.StatusCode, body, Header(response, ImageEndpoints.ViaHeader), Header(response, ImageEndpoints.VariantHeader));
    }

    /// <summary>Every call to the image library in any process, dead ones included, as "id/variant".</summary>
    protected IReadOnlyList<string> Renders() => ReadMarks("renders");

    protected static string? Header(HttpResponseMessage response, string name) => response.Headers.TryGetValues(name, out var values) ? values.Single() : null;

    protected void Hold(PausePoint point) => File.WriteAllText(HoldPath(point), "");

    protected void Release(PausePoint point) => File.Delete(HoldPath(point));

    /// <summary>The processes that have been stopped at this point, in no special order.</summary>
    protected IReadOnlyList<int> HeldAt(PausePoint point) => [.. ReadMarks($"at-{point}").Select(line => int.Parse(line, CultureInfo.InvariantCulture))];

    protected LocalServer ServerWith(int processId) => Servers.Single(server => server.ProcessId == processId);

    protected async Task UntilWaitingAsync(int callers) => await UntilAsync(
        $"{callers} requests are waiting", async () => (await Task.WhenAll(Servers.Select(server => server.StatusAsync()))).Sum(status => status.Stats.Waiting) == callers);

    protected static Task UntilAsync(string condition, Func<bool> holds) => UntilAsync(condition, () => Task.FromResult(holds()));

    protected static async Task UntilAsync(string condition, Func<Task<bool>> holds)
    {
        var clock = Stopwatch.StartNew();
        while (!await holds())
        {
            Assert.True(clock.Elapsed < Patience, $"Gave up waiting until {condition}.");
            await Task.Delay(30);
        }
    }

    protected string[] FilesIn(string folder) => Directory.GetFiles(Path.Combine(Store, folder), "*", SearchOption.AllDirectories);

    /// <summary>Every file that has the name of a variant must be a whole one, at any time.</summary>
    protected void AssertEveryVariantIsWhole()
    {
        foreach (var path in FilesIn("variants"))
        {
            var file = File.ReadAllBytes(path);
            Assert.Equal(VariantFile.HeaderFor(file[VariantFile.HeaderBytes..]), file[..VariantFile.HeaderBytes]);
        }
    }

    private string HoldPath(PausePoint point) => Path.Combine(Marks, $"hold-{point}");

    private List<string> ReadMarks(string kind)
    {
        var lines = new ConcurrentBag<string>();
        foreach (var path in Directory.GetFiles(Marks, $"{kind}.*.log"))
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(file);
            while (reader.ReadLine() is { } line)
            {
                lines.Add(line);
            }
        }

        return [.. lines];
    }

    protected sealed record Answer(HttpStatusCode Status, byte[] Body, string? Via, string? Variant)
    {
        /// <summary>Decodes the whole image. Throws if anything is wrong with it.</summary>
        public Image Decode()
        {
            Assert.Equal(HttpStatusCode.OK, Status);
            return Image.NewFromBuffer(Body, failOn: Enums.FailOn.Warning).CopyMemory();
        }
    }
}
