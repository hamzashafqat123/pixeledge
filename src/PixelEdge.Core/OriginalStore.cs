using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PixelEdge.Core;

/// <summary>
/// The uploaded files, named by the SHA-256 of their bytes. Next to each is a small JSON file with the facts from its
/// header. It is written last, so an original exists for the rest of the program only when it is complete.
/// </summary>
public sealed class OriginalStore
{
    internal const string UploadPrefix = "upload-";
    private const int RememberedFacts = 10_000;
    private static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };

    private readonly PixelEdgeOptions _options;
    private readonly IImageCodec _codec;
    private readonly WorkGate _gate;
    private readonly string _originals;
    private readonly string _temporary;
    private readonly ConcurrentDictionary<string, Original> _known = new(StringComparer.Ordinal);

    public OriginalStore(PixelEdgeOptions options, IImageCodec codec, WorkGate gate)
    {
        (_options, _codec, _gate) = (options, codec, gate);
        _originals = Path.Combine(options.Store, "originals");
        _temporary = Path.Combine(options.Store, "tmp");
        Directory.CreateDirectory(_originals);
        Directory.CreateDirectory(_temporary);
    }

    /// <summary>An id is a file name here, so nothing but 64 lower-case hex digits gets past this point.</summary>
    public static bool IsId(string id) => id.Length == 64 && id.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    public async Task<Original> FindAsync(string id, CancellationToken stop)
    {
        if (!IsId(id))
        {
            throw new BadRequestException("An id is 64 lower-case hexadecimal digits.");
        }

        if (_known.TryGetValue(id, out var known))
        {
            return known;
        }

        var path = PathOf(id);
        try
        {
            var facts = JsonSerializer.Deserialize<ImageFacts>(await File.ReadAllBytesAsync(path + ".json", stop), Json)!;
            return Remember(new Original(id, path, facts));
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new OriginalNotFoundException(id);
        }
    }

    public async Task<(Original Original, bool Created)> AddAsync(Stream body, string? declaredType, CancellationToken stop)
    {
        using var place = _gate.Admit();
        var temporary = Path.Combine(_temporary, UploadPrefix + Guid.NewGuid().ToString("n"));
        try
        {
            var id = await ReceiveAsync(body, temporary, stop);
            try
            {
                return (await FindAsync(id, stop), false);
            }
            catch (OriginalNotFoundException)
            {
                // New. Look at it more closely.
            }

            var facts = await CheckAsync(temporary, declaredType, stop);
            var path = PathOf(id);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await PublishAsync(temporary, path, stop);

            await using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(file, facts, Json, stop);
                file.Flush(flushToDisk: true);
            }

            await PublishAsync(temporary, path + ".json", stop);
            return (Remember(new Original(id, path, facts)), true);
        }
        finally
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // A sweep removes it later. The result of the upload is already decided.
            }
        }
    }

    private async Task<ImageFacts> CheckAsync(string path, string? declaredType, CancellationToken stop)
    {
        using var slot = await _gate.EnterAsync(stop);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(_options.RenderTimeout);
        try
        {
            return await Task.Run(
                () =>
                {
                    var facts = _codec.Inspect(path);
                    var type = declaredType?.Split(';')[0].Trim().ToLowerInvariant();
                    if (type is not (null or "" or "application/octet-stream") && type != Variant.ContentType(facts.Format))
                    {
                        throw new ImageRejectedException(
                            Rejection.UnsupportedType, $"The file is {Variant.ContentType(facts.Format)}, but the Content-Type says something else.");
                    }

                    _codec.Verify(path, limit.Token);
                    return facts;
                },
                CancellationToken.None);
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested)
        {
            throw new ImageRejectedException(Rejection.NotRenderable, "The image takes too long to decode.");
        }
    }

    private async Task<string> ReceiveAsync(Stream body, string path, CancellationToken stop)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 0, useAsync: true);
        var buffer = new byte[81920];
        long total = 0;
        int count;
        while ((count = await body.ReadAsync(buffer, stop)) > 0)
        {
            total += count;
            if (total > _options.MaxUploadBytes)
            {
                throw new ImageRejectedException(Rejection.TooLarge, $"An upload may have at most {_options.MaxUploadBytes} bytes.");
            }

            hash.AppendData(buffer, 0, count);
            await file.WriteAsync(buffer.AsMemory(0, count), stop);
        }

        file.Flush(flushToDisk: true);
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static async Task PublishAsync(string from, string to, CancellationToken stop)
    {
        try
        {
            await FileMoves.MoveAsync(from, to, overwrite: false, stop);
        }
        catch (IOException) when (File.Exists(to))
        {
            // Someone else has uploaded the same bytes. The name is their hash, so the contents are equal.
        }
    }

    private string PathOf(string id) => Path.Combine(_originals, id[..2], id);

    private Original Remember(Original original)
    {
        if (_known.Count >= RememberedFacts)
        {
            _known.Clear(); // Rare and harmless: the facts are read from disk again.
        }

        return _known[original.Id] = original;
    }
}
