using PixelEdge.Core;
using PixelEdge.Tests;

namespace PixelEdge.ProcessTests;

/// <summary>The first guarantee: three processes, one store, one render per variant.</summary>
public sealed class OneRenderTests() : ServerGroup(3, ("MaxRenders", "2"))
{
    [Fact]
    public async Task A_burst_for_one_variant_is_one_render()
    {
        var id = await UploadQuartersAsync();
        Hold(PausePoint.Rendering);
        var requests = Enumerable.Range(0, 300).Select(i => GetAsync(Servers[i % 3], id, "w=640&fmt=webp")).ToList();
        await UntilWaitingAsync(300);
        await UntilAsync("a render has begun", () => HeldAt(PausePoint.Rendering).Count > 0);
        await Task.Delay(300); // Not needed for a correct server. It gives a wrong one time to start more.
        Release(PausePoint.Rendering);

        var answers = await Task.WhenAll(requests);
        Assert.Single(Renders());
        Assert.Single(answers.Select(answer => VariantFile.TagOf(answer.Body)).Distinct());
        Assert.Equal(1, answers.Count(answer => answer.Via == "render"));
        using var image = answers[0].Decode();
        Assert.Equal((640, 427, "webpload_buffer"), (image.Width, image.Height, image.Get("vips-loader")));
        Pictures.AssertQuarters(image);
    }

    /// <summary>No barrier: requests come before, during and after each render, in a random order that is the same in every run.</summary>
    [Fact]
    public async Task A_burst_for_many_variants_is_one_render_each()
    {
        string[] ids = [await UploadQuartersAsync(900, 600), await UploadQuartersAsync(600, 900)];
        var variants = (from id in ids
                        from width in new[] { 64, 96, 160, 240, 320 }
                        from rest in new[] { "fmt=webp", "fmt=jpeg", "fmt=png", $"fmt=webp&fit=cover&h={width}" }
                        select (id, $"w={width}&{rest}")).ToList();
        var requests = Enumerable.Range(0, 1200).Select(i => variants[i % variants.Count]).ToArray();
        new Random(8205).Shuffle(requests);

        await Parallel.ForEachAsync(requests.Select((request, i) => (request, i)), new ParallelOptions { MaxDegreeOfParallelism = 24 }, async (item, _) =>
        {
            var answer = await GetAsync(Servers[item.i % 3], item.request.id, item.request.Item2);
            Assert.Equal(System.Net.HttpStatusCode.OK, answer.Status);
        });

        Assert.Equal(variants.Count, Renders().Count);
        Assert.Equal(variants.Count, Renders().Distinct().Count());
        Assert.Equal(variants.Count, FilesIn("variants").Length);
        AssertEveryVariantIsWhole();
    }

    [Fact]
    public async Task Equivalent_urls_share_one_render_on_all_servers()
    {
        var id = await UploadQuartersAsync(1500, 1000);
        string[] queries =
        [
            "w=640&fmt=webp", "fmt=webp&w=640", "w=640&fmt=webp&q=80&fit=inside&dpr=1", "w=320&dpr=2&fmt=webp", "w=500&fmt=webp", "h=427&fmt=webp",
            "w=640&h=427&fit=cover&fmt=webp",
        ];
        foreach (var (query, i) in queries.Select((query, i) => (query, i)))
        {
            Assert.Equal("r1-640x427-inside-q80.webp", (await GetAsync(Servers[i % 3], id, query)).Variant);
        }

        Assert.Single(Renders());

        // Larger than the original: it stays as it is, whatever was asked for.
        foreach (var query in new[] { "fmt=png", "w=1500&fmt=png", "w=9999&fmt=png&q=12", "h=9999&dpr=3&fmt=png" })
        {
            using var image = (await GetAsync(Servers[1], id, query)).Decode();
            Assert.Equal((1500, 1000), (image.Width, image.Height));
        }

        Assert.Equal(2, Renders().Count);
    }

    /// <summary>The lock belongs to a process that lives, so nobody else may start the same work, however long it takes.</summary>
    [Fact]
    public async Task A_slow_renderer_keeps_its_work()
    {
        var id = await UploadQuartersAsync();
        var impatient = await StartAsync(("WaitLimit", "00:00:01"));
        Servers.Add(impatient);
        Hold(PausePoint.Rendering);
        var slow = GetAsync(Servers[0], id, "w=320&fmt=png");
        await UntilAsync("the slow render has begun", () => HeldAt(PausePoint.Rendering).Count == 1);

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, (await GetAsync(impatient, id, "w=320&fmt=png")).Status);
        }

        Release(PausePoint.Rendering);
        Assert.Equal(System.Net.HttpStatusCode.OK, (await slow).Status);
        Assert.Equal("hit", (await GetAsync(impatient, id, "w=320&fmt=png")).Via);
        Assert.Single(Renders());
    }
}
