using System.Net;
using System.Net.Http.Json;
using NetVips;
using PixelEdge.Core;
using PixelEdge.Server;

namespace PixelEdge.ProcessTests;

/// <summary>A store that has room for only a few of the variants, so files are removed all the time while others read them.</summary>
public sealed class EvictionTests() : ServerGroup(3, ("VariantBytes", "400000"), ("SweepInterval", "00:00:00.050"), ("TouchInterval", "00:00:00"))
{
    [Fact]
    public async Task Readers_get_whole_images_while_files_are_removed()
    {
        using var noise = Image.Gaussnoise(700, 500, sigma: 40, mean: 128).Cast(Enums.BandFormat.Uchar);
        using var response = await UploadAsync(noise.PngsaveBuffer());
        response.EnsureSuccessStatusCode();
        var id = (await response.Content.ReadFromJsonAsync<UploadReply>())!.Id;
        var queries = Enumerable.Range(0, 30).Select(i => $"w=320&h={150 + (i * 3)}&fit=cover&fmt=png").ToArray();

        await Parallel.ForEachAsync(Enumerable.Range(0, 1500), new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (i, _) =>
        {
            // Half of the requests go to three popular variants, the others go round.
            var answer = await GetAsync(Servers[i % 3], id, queries[i % 2 == 0 ? i / 2 % 3 : i / 2 % 30]);
            Assert.Equal(HttpStatusCode.OK, answer.Status);
        });

        var renders = Renders();
        Assert.True(renders.Count > 60, $"Only {renders.Count} renders, so hardly anything was removed and this test has shown nothing.");
        await UntilAsync("the store is within its limit", () => FilesIn("variants").Sum(SizeOf) <= 400_000);
        AssertEveryVariantIsWhole();
    }

    private static long SizeOf(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch (FileNotFoundException)
        {
            return 0; // Removed since the folder was listed.
        }
    }
}

/// <summary>The first server has all the room it wants. One that wants to remove everything comes later.</summary>
public sealed class SlowReaderTests() : ServerGroup(1)
{
    [Fact]
    public async Task A_file_stays_while_a_slow_client_reads_it()
    {
        using var noise = Image.Gaussnoise(2600, 1700, sigma: 60, mean: 128).Cast(Enums.BandFormat.Uchar);
        using var colour = noise.Bandjoin(noise.Rot180(), noise.Flip(Enums.Direction.Vertical)).Copy(interpretation: Enums.Interpretation.Srgb);
        using var upload = await UploadAsync(colour.JpegsaveBuffer(q: 90));
        upload.EnsureSuccessStatusCode();
        var id = (await upload.Content.ReadFromJsonAsync<UploadReply>())!.Id;

        // About 12 MB, far more than all buffers between the disk and the client, so the server has to keep its file open.
        await GetAsync(Servers[0], id, "fmt=png");
        await GetAsync(Servers[0], id, "w=320&fmt=png");
        using var slow = await Http.GetAsync(UrlOf(Servers[0], id, "fmt=png"), HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal("hit", Header(slow, ImageEndpoints.ViaHeader));
        await using var body = await slow.Content.ReadAsStreamAsync();
        var start = new byte[10_000];
        await body.ReadExactlyAsync(start);

        Servers.Add(await StartAsync(("VariantBytes", "0"), ("SweepInterval", "00:00:00.050")));
        await UntilAsync("everything else was removed", () => FilesIn("variants").Length == 1);
        await GetAsync(Servers[1], id, "w=160&fmt=png"); // And once more, so that at least one full sweep has met the open file.
        await UntilAsync("everything else was removed again", () => FilesIn("variants").Length == 1);
        var path = Assert.Single(FilesIn("variants"));
        Assert.EndsWith("2600x1700-inside.png", path);

        using var rest = new MemoryStream();
        await body.CopyToAsync(rest);
        byte[] all = [.. start, .. rest.ToArray()];
        Assert.Equal($"\"{VariantFile.TagOf(all)}\"", slow.Headers.ETag!.Tag);
        await UntilAsync("the file is removed after its reader has gone", () => !File.Exists(path));
    }
}
