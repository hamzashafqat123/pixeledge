using System.Net;
using NetVips;
using PixelEdge.Core;
using PixelEdge.Tests;

namespace PixelEdge.ProcessTests;

/// <summary>Limits on work, and input that means harm. One render at a time and two places in the queue.</summary>
public sealed class LimitTests() : ServerGroup(1, ("MaxRenders", "1"), ("MaxQueue", "2"), ("MaxUploadBytes", "300000"), ("RenderTimeout", "00:10:00"))
{
    [Fact]
    public async Task A_full_queue_answers_503_and_goes_on_serving_what_it_has()
    {
        var server = Servers[0];
        var id = await UploadQuartersAsync();
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(server, id, "w=32&fmt=png")).Status);
        Hold(PausePoint.Rendering);
        var accepted = new[] { 64, 96, 128 }.Select(width => GetAsync(server, id, $"w={width}&fmt=png")).ToList();
        await UntilWaitingAsync(3);
        await UntilAsync("the first render has begun", () => Renders().Count == 2);

        using (var refused = await Http.GetAsync(UrlOf(server, id, "w=160&fmt=png")).WaitAsync(TimeSpan.FromMinutes(1)))
        {
            await AssertProblemAsync(HttpStatusCode.ServiceUnavailable, refused);
            Assert.True(refused.Headers.RetryAfter?.Delta > TimeSpan.Zero);
        }

        using (var upload = await UploadAsync(Pictures.Quarters(20, 20).PngsaveBuffer()))
        {
            await AssertProblemAsync(HttpStatusCode.ServiceUnavailable, upload); // Uploads are decoded too, so they queue as well.
        }

        accepted.Add(GetAsync(server, id, "w=128&fmt=png"));
        await UntilWaitingAsync(4);
        Assert.Equal("hit", (await GetAsync(server, id, "w=32&fmt=png")).Via);

        Release(PausePoint.Rendering);
        Assert.All(await Task.WhenAll(accepted), answer => Assert.Equal(HttpStatusCode.OK, answer.Status));
        Assert.Equal(4, Renders().Count);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(server, id, "w=160&fmt=png")).Status);
    }

    [Fact]
    public async Task When_a_client_leaves_its_queued_work_is_dropped()
    {
        var server = Servers[0];
        var id = await UploadQuartersAsync();
        Hold(PausePoint.Rendering);
        using var leaves = new CancellationTokenSource();
        var running = Http.GetAsync(UrlOf(server, id, "w=64&fmt=png"), leaves.Token);
        await UntilAsync("the render has begun", () => Renders().Count == 1);
        var queued = Http.GetAsync(UrlOf(server, id, "w=96&fmt=png"), leaves.Token);
        await UntilWaitingAsync(2);

        await leaves.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        await UntilAsync("only the running one is left", async () => (await server.StatusAsync()).Stats is { Admitted: 1, Waiting: 0 });
        Release(PausePoint.Rendering);
        await UntilAsync("it is done", async () => (await server.StatusAsync()).Stats.Admitted == 0);

        Assert.Equal("hit", (await GetAsync(server, id, "w=64&fmt=png")).Via); // Begun, so it was finished and kept.
        Assert.Single(Renders());
    }

    [Fact]
    public async Task Bombs_broken_files_and_other_types_are_refused()
    {
        using var quarters = Pictures.Quarters(300, 200);
        var jpeg = quarters.JpegsaveBuffer();
        await RefusedAsync(HttpStatusCode.RequestEntityTooLarge, Pictures.PngThatClaims(50_000, 50_000));
        await RefusedAsync(HttpStatusCode.UnprocessableEntity, Pictures.PngThatClaims(4000, 4000)); // A size we accept, but there are no pixels.
        await RefusedAsync(HttpStatusCode.UnprocessableEntity, jpeg[..(jpeg.Length / 2)]);
        await RefusedAsync(HttpStatusCode.UnsupportedMediaType, "<svg xmlns='http://www.w3.org/2000/svg'/>"u8.ToArray(), "image/svg+xml");
        await RefusedAsync(HttpStatusCode.UnsupportedMediaType, "<html><script>alert(1)</script>"u8.ToArray(), "image/png");
        await RefusedAsync(HttpStatusCode.UnsupportedMediaType, jpeg, "image/png");
        await RefusedAsync(HttpStatusCode.UnsupportedMediaType, []);
        await RefusedAsync(HttpStatusCode.RequestEntityTooLarge, new byte[300_001]);

        // The same without a Content-Length, so the size is only known while it arrives.
        using (var endless = new StreamContent(new Unsized(new byte[400_000])))
        using (var response = await UploadAsync([], content: endless))
        {
            await AssertProblemAsync(HttpStatusCode.RequestEntityTooLarge, response);
        }

        using (var response = await UploadAsync(jpeg, key: "wrong key"))
        {
            await AssertProblemAsync(HttpStatusCode.Unauthorized, response);
        }

        Assert.Empty(FilesIn("originals"));
        Assert.Empty(FilesIn("tmp"));

        // The server is well, and the same file twice is one original.
        using var first = await UploadAsync(jpeg, "image/jpeg");
        using var second = await UploadAsync(jpeg);
        Assert.Equal((HttpStatusCode.Created, HttpStatusCode.OK), (first.StatusCode, second.StatusCode));
        Assert.Equal(2, FilesIn("originals").Length);
    }

    [Fact]
    public async Task Urls_that_are_not_signed_or_not_valid_reach_nothing()
    {
        var server = Servers[0];
        var id = await UploadQuartersAsync();
        var good = UrlOf(server, id, "w=64&fmt=png").PathAndQuery;
        await RefusedUrlAsync(HttpStatusCode.Forbidden, $"/i/{id}?w=64");
        await RefusedUrlAsync(HttpStatusCode.Forbidden, good.Replace("w=64", "w=65"));
        await RefusedUrlAsync(HttpStatusCode.Forbidden, good + "&x=1");
        await RefusedUrlAsync(HttpStatusCode.Forbidden, good + "&w=64");
        await RefusedUrlAsync(HttpStatusCode.Forbidden, good + good[good.IndexOf("&sig", StringComparison.Ordinal)..]);
        await RefusedUrlAsync(HttpStatusCode.Forbidden, "/i/..%2f..%2fappsettings.json?w=64");

        // Signed by us, and still not a file name that leads anywhere.
        foreach (var name in new[] { "../../locks/self-test", "..\\..\\locks\\self-test", id.ToUpperInvariant(), id + ".json", id[..63], "C:evil", new string('0', 63) + "\n" })
        {
            var seenByServer = name.Replace("/", "%2F"); // The router leaves an escaped slash as it is.
            await RefusedUrlAsync(HttpStatusCode.BadRequest, $"/i/{Uri.EscapeDataString(name)}?w=64&sig={Signer.Sign(seenByServer, [new("w", "64")])}");
        }

        await RefusedUrlAsync(HttpStatusCode.NotFound, UrlOf(server, new string('0', 64), "w=64").PathAndQuery);
        await RefusedUrlAsync(HttpStatusCode.BadRequest, UrlOf(server, id, "w=-1").PathAndQuery);
        Assert.Empty(Renders());
        Assert.Empty(FilesIn("variants"));

        async Task RefusedUrlAsync(HttpStatusCode expected, string path)
        {
            using var response = await Http.GetAsync(new Uri(server.Url, path));
            await AssertProblemAsync(expected, response);
        }
    }

    private async Task RefusedAsync(HttpStatusCode expected, byte[] body, string? type = null)
    {
        using var response = await UploadAsync(body, type);
        await AssertProblemAsync(expected, response);
    }

    private static async Task AssertProblemAsync(HttpStatusCode expected, HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(expected == response.StatusCode, $"Expected {expected}, got {response.StatusCode}: {text}");
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.True(response.Headers.CacheControl?.NoStore);
    }

    private sealed class Unsized(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }
}
