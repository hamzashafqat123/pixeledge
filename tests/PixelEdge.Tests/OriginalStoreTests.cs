using PixelEdge.Core;

namespace PixelEdge.Tests;

/// <summary>Uploads that are interrupted, repeated or refused.</summary>
public sealed class OriginalStoreTests : IDisposable
{
    private readonly TemporaryFolder _folder = new();
    private readonly WorkGate _gate = new(2, 10);
    private readonly byte[] _image;

    public OriginalStoreTests()
    {
        using var picture = Pictures.Quarters(300, 200);
        _image = picture.JpegsaveBuffer();
    }

    [Fact]
    public async Task The_id_is_the_hash_of_the_bytes_and_another_process_finds_them()
    {
        var (original, created) = await Store().AddAsync(new MemoryStream(_image), "image/jpeg", CancellationToken.None);
        Assert.True(created);
        Assert.Equal(VariantFile.TagOf(_image), original.Id);
        Assert.Equal(original, await Store().FindAsync(original.Id, CancellationToken.None));
        Assert.Equal(_image, File.ReadAllBytes(original.Path));
        Assert.False((await Store().AddAsync(new MemoryStream(_image), null, CancellationToken.None)).Created);
    }

    /// <summary>The process died after the first rename and before the second.</summary>
    [Fact]
    public async Task Half_an_upload_does_not_exist_and_can_be_repeated()
    {
        var (original, _) = await Store().AddAsync(new MemoryStream(_image), null, CancellationToken.None);
        File.Delete(original.Path + ".json");
        await Assert.ThrowsAsync<OriginalNotFoundException>(() => Store().FindAsync(original.Id, CancellationToken.None));
        Assert.True((await Store().AddAsync(new MemoryStream(_image), null, CancellationToken.None)).Created);
        Assert.Equal(original, await Store().FindAsync(original.Id, CancellationToken.None));
    }

    [Fact]
    public async Task The_same_file_from_many_sides_at_once_is_one_original()
    {
        OriginalStore[] stores = [Store(), Store()];
        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(i => Task.Run(
            () => stores[i % 2].AddAsync(new MemoryStream(_image), null, CancellationToken.None))));
        Assert.Single(results.Select(result => result.Original).Distinct());
        Assert.Equal(2, Directory.GetFiles(Path.Combine(_folder.Path, "originals"), "*", SearchOption.AllDirectories).Length);
        Assert.Empty(Directory.GetFiles(Path.Combine(_folder.Path, "tmp")));
        Assert.Equal((0, 0), (_gate.Admitted, _gate.Running));
    }

    public void Dispose()
    {
        _gate.Dispose();
        _folder.Dispose();
    }

    private OriginalStore Store() => new(new PixelEdgeOptions { Store = _folder.Path }, Pictures.Codec, _gate);
}
