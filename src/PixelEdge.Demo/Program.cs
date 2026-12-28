using PixelEdge.Demo;

if (args is ["bench", ..])
{
    await Benchmark.RunAsync();
    return;
}

// These keys are public, because they are in this file. They protect nothing; a real server gets its own.
const string signingKey = "demo-signing-key-not-secret";
const string uploadKey = "demo-upload-key-not-secret";
var store = Path.Combine(Path.GetTempPath(), "pixeledge-demo");
int[] ports = [8205, 8215, 8225];

var servers = new List<LocalServer>();
using var stopped = new ManualResetEventSlim();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stopped.Set();
};
try
{
    Console.WriteLine("Starting three servers. The first start draws the sample pictures.");
    foreach (var port in ports.Reverse())
    {
        servers.Add(await LocalServer.StartAsync(
            ("ListenUrl", $"http://127.0.0.1:{port}"),
            ("Name", $"server-{port}"),
            ("Store", store),
            ("SigningKey", signingKey),
            ("UploadKey", uploadKey),
            ("Demo", port == ports[0] ? "true" : "false"),
            ("DemoPeers", string.Join(',', ports.Skip(1).Select(peer => $"http://127.0.0.1:{peer}")))));
    }

    Console.WriteLine($"Demo page:  http://127.0.0.1:{ports[0]}");
    Console.WriteLine($"API docs:   http://127.0.0.1:{ports[0]}/swagger");
    Console.WriteLine($"Store:      {store}");
    Console.WriteLine($"Upload key: {uploadKey}");
    Console.WriteLine("Ctrl+C stops everything.");
    stopped.Wait();
}
finally
{
    foreach (var server in servers)
    {
        await server.DisposeAsync();
    }
}
