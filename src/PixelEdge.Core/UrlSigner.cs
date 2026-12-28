using System.Security.Cryptography;
using System.Text;

namespace PixelEdge.Core;

/// <summary>
/// Only someone who has the key can make a URL, so nobody can order unlimited sizes. Signed is: the id, a line feed, and
/// the parameters as name=value, sorted by name and joined with '&amp;'. This is a few lines in any language.
/// </summary>
public sealed class UrlSigner
{
    public const string Parameter = "sig";
    public const int ShortestKey = 16;
    private readonly byte[] _key;

    public UrlSigner(string key)
    {
        if (key is null || key.Length < ShortestKey)
        {
            throw new InvalidOperationException($"A key needs at least {ShortestKey} characters.");
        }

        _key = Encoding.UTF8.GetBytes(key);
    }

    public string Sign(string id, IEnumerable<KeyValuePair<string, string>> parameters) => Convert.ToHexString(Compute(id, parameters)).ToLowerInvariant();

    public bool IsValid(string id, IEnumerable<KeyValuePair<string, string>> parameters, string? signature)
    {
        if (signature is not { Length: 64 } || !signature.All(char.IsAsciiHexDigit))
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(Compute(id, parameters), Convert.FromHexString(signature));
    }

    /// <summary>A path with its signature, ready to be put in a page.</summary>
    public string PathFor(string id, params (string Name, string Value)[] parameters)
    {
        var pairs = parameters.Select(p => KeyValuePair.Create(p.Name, p.Value)).ToList();
        return $"/i/{id}?{string.Concat(pairs.Select(p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value)}&"))}{Parameter}={Sign(id, pairs)}";
    }

    private byte[] Compute(string id, IEnumerable<KeyValuePair<string, string>> parameters)
    {
        var sorted = parameters.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}={p.Value}");
        return HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes($"{id}\n{string.Join('&', sorted)}"));
    }
}
