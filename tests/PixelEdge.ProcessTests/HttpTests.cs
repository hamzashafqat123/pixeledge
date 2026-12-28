using System.Net;
using System.Net.Http.Headers;
using PixelEdge.Core;
using PixelEdge.Server;

namespace PixelEdge.ProcessTests;

/// <summary>What caches and browsers rely on.</summary>
public sealed class HttpTests() : ServerGroup(2)
{
    [Fact]
    public async Task The_format_is_negotiated_and_caches_are_told_so()
    {
        var id = await UploadQuartersAsync();
        using var modern = await SendAsync(id, "w=320", r => r.Headers.Accept.ParseAdd("image/avif,image/webp,*/*;q=0.8"));
        using var old = await SendAsync(id, "w=320", r => r.Headers.Accept.ParseAdd("*/*"));
        Assert.Equal(("image/webp", "image/jpeg"), (TypeOf(modern), TypeOf(old)));
        Assert.All(new[] { modern, old }, response => Assert.Equal(["Accept"], response.Headers.Vary));
        Assert.NotEqual(modern.Headers.ETag, old.Headers.ETag);

        // With the format in the URL there is nothing to vary on, and all Accept headers may share one cache entry.
        using var fixedFormat = await SendAsync(id, "w=320&fmt=webp", r => r.Headers.Accept.ParseAdd("*/*"));
        Assert.Equal("image/webp", TypeOf(fixedFormat));
        Assert.Empty(fixedFormat.Headers.Vary);
        Assert.Equal(modern.Headers.ETag, fixedFormat.Headers.ETag);
    }

    [Fact]
    public async Task Success_may_be_kept_for_ever_and_a_known_tag_saves_the_body()
    {
        var id = await UploadQuartersAsync();
        using var first = await SendAsync(id, "w=320");
        var tag = first.Headers.ETag!;
        Assert.False(tag.IsWeak);
        Assert.Equal("public, max-age=31536000, immutable", first.Headers.GetValues("Cache-Control").Single());
        Assert.Equal("nosniff", Header(first, "X-Content-Type-Options"));

        foreach (var known in new[] { tag.Tag, $"\"other\", {tag.Tag}", $"W/{tag.Tag}", "*" })
        {
            using var same = await SendAsync(id, "w=320", r => r.Headers.TryAddWithoutValidation("If-None-Match", known), server: 1);
            Assert.Equal(HttpStatusCode.NotModified, same.StatusCode);
            Assert.Empty(await same.Content.ReadAsByteArrayAsync());
            Assert.Equal((tag, true), (same.Headers.ETag, same.Headers.CacheControl!.Public));
            Assert.Equal(["Accept"], same.Headers.Vary);
        }

        using var changed = await SendAsync(id, "w=320", r => r.Headers.TryAddWithoutValidation("If-None-Match", "\"other\""));
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
    }

    [Fact]
    public async Task Head_has_the_headers_of_get_and_no_body()
    {
        var id = await UploadQuartersAsync();
        using var head = await SendAsync(id, "w=320&fmt=png", r => r.Method = HttpMethod.Head); // Also when nothing has been made yet.
        using var get = await SendAsync(id, "w=320&fmt=png", server: 1);
        Assert.Equal(HttpStatusCode.OK, head.StatusCode);
        Assert.Empty(await head.Content.ReadAsByteArrayAsync());
        Assert.Equal(get.Content.Headers.ContentLength, head.Content.Headers.ContentLength);
        Assert.Equal((get.Headers.ETag, TypeOf(get)), (head.Headers.ETag, TypeOf(head)));
        Assert.Equal(get.Headers.CacheControl, head.Headers.CacheControl);
        Assert.Single(Renders());
    }

    /// <summary>The first answer comes from memory and later ones from the file, so both are asked.</summary>
    [Fact]
    public async Task Ranges_are_exact_from_memory_and_from_disk()
    {
        var id = await UploadQuartersAsync();
        foreach (var expected in new[] { "render", "hit" })
        {
            using var part = await SendAsync(id, "w=320&fmt=png", r => r.Headers.Range = new RangeHeaderValue(10, 109));
            Assert.Equal((HttpStatusCode.PartialContent, expected), (part.StatusCode, Header(part, ImageEndpoints.ViaHeader)));
            var whole = (await GetAsync(Servers[1], id, "w=320&fmt=png")).Body;
            Assert.Equal(whole[10..110], await part.Content.ReadAsByteArrayAsync());
            Assert.Equal(new ContentRangeHeaderValue(10, 109, whole.Length), part.Content.Headers.ContentRange);

            using var end = await SendAsync(id, "w=320&fmt=png", r => r.Headers.Range = new RangeHeaderValue(null, 7));
            Assert.Equal(whole[^7..], await end.Content.ReadAsByteArrayAsync());

            using var beyond = await SendAsync(id, "w=320&fmt=png", r => r.Headers.Range = new RangeHeaderValue(whole.Length, null));
            Assert.Equal((HttpStatusCode.RequestedRangeNotSatisfiable, true), (beyond.StatusCode, beyond.Headers.CacheControl!.NoStore));

            using var other = await SendAsync(id, "w=320&fmt=png", r =>
            {
                r.Headers.Range = new RangeHeaderValue(10, 109);
                r.Headers.IfRange = new RangeConditionHeaderValue("\"another version\"");
            });
            Assert.Equal((HttpStatusCode.OK, whole.Length), (other.StatusCode, (await other.Content.ReadAsByteArrayAsync()).Length));
        }
    }

    [Fact]
    public async Task An_upload_on_one_server_is_known_to_the_other_after_a_restart_too()
    {
        var id = await UploadQuartersAsync();
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(Servers[1], id, "w=64&fmt=png")).Status);
        await Servers[0].KillAsync();
        Servers[0] = await StartAsync();
        Assert.Equal("hit", (await GetAsync(Servers[0], id, "w=64&fmt=png")).Via);
        Assert.Single(Renders());
    }

    private static string? TypeOf(HttpResponseMessage response) => response.Content.Headers.ContentType?.MediaType;

    private async Task<HttpResponseMessage> SendAsync(string id, string query, Action<HttpRequestMessage>? change = null, int server = 0)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, UrlOf(Servers[server], id, query));
        change?.Invoke(request);
        return await Http.SendAsync(request);
    }
}
