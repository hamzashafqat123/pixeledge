using PixelEdge.Core;

namespace PixelEdge.Server;

public sealed record ServerSettings
{
    /// <summary>Port 0 lets the system choose a free port. The server prints the address it got.</summary>
    public string ListenUrl { get; init; } = "http://127.0.0.1:8205";

    /// <summary>Shown in the X-PixelEdge-Node header.</summary>
    public string Name { get; init; } = Environment.MachineName;

    /// <summary>Makes and checks the signatures of image URLs. All servers of one site need the same key.</summary>
    public string SigningKey { get; init; } = "";

    /// <summary>Allows uploads, as a bearer token.</summary>
    public string UploadKey { get; init; } = "";

    /// <summary>Serves the demo page, and signs any URL for anyone who asks. Never switch this on where the key matters.</summary>
    public bool Demo { get; init; }

    /// <summary>The other servers on the same store, comma-separated. Only the demo page uses this.</summary>
    public string DemoPeers { get; init; } = "";

    /// <summary>For the demo and the tests: stop when the parent process is gone.</summary>
    public bool StopWhenInputCloses { get; init; }

    /// <summary>For the tests: a folder with a log of all renders, and with files that hold a process at a pause point.</summary>
    public string? TestFolder { get; init; }

    public static ServerSettings From(IConfiguration configuration)
    {
        var settings = configuration.GetSection("PixelEdge").Get<ServerSettings>() ?? new ServerSettings();
        foreach (var (name, key) in new[] { (nameof(SigningKey), settings.SigningKey), (nameof(UploadKey), settings.UploadKey) })
        {
            if (key.Length < UrlSigner.ShortestKey)
            {
                throw new InvalidOperationException($"Set PixelEdge__{name} to a random text of at least {UrlSigner.ShortestKey} characters.");
            }
        }

        return settings;
    }
}
