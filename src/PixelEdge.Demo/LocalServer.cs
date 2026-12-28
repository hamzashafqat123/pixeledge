using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Json;
using PixelEdge.Server;

namespace PixelEdge.Demo;

/// <summary>One server as its own operating system process. Used by the demo, the benchmark and the process tests.</summary>
public sealed class LocalServer : IAsyncDisposable
{
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(180);
    private static readonly HttpClient Http = new(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromMinutes(2) };
    private readonly Process _process;

    private LocalServer(Process process, Uri url) => (_process, Url) = (process, url);

    public Uri Url { get; }

    public int ProcessId => _process.Id;

    /// <summary>Settings are names of the PixelEdge section. They travel as environment variables, because a command line is visible to others.</summary>
    public static async Task<LocalServer> StartAsync(params (string Name, string Value)[] settings)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "PixelEdge.Server.dll"));
        start.ArgumentList.Add($"--contentRoot={AppContext.BaseDirectory}");
        start.Environment["PixelEdge__StopWhenInputCloses"] = "true";
        start.Environment["Logging__LogLevel__Default"] = "Warning";
        foreach (var (name, value) in settings)
        {
            start.Environment[$"PixelEdge__{name}"] = value;
        }

        var output = new ConcurrentQueue<string>();
        var ready = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        void Read(string? line)
        {
            if (line is null)
            {
                return;
            }

            output.Enqueue(line);
            if (output.Count > 100)
            {
                output.TryDequeue(out _);
            }

            if (line.StartsWith(ServerOutput.ReadyPrefix, StringComparison.Ordinal))
            {
                ready.TrySetResult(new Uri(line[ServerOutput.ReadyPrefix.Length..]));
            }
            else if (ready.Task.IsCompleted)
            {
                Console.Error.WriteLine(line); // Warnings and errors of a running server.
            }
        }

        process.OutputDataReceived += (_, e) => Read(e.Data);
        process.ErrorDataReceived += (_, e) => Read(e.Data);
        process.Exited += (_, _) => ready.TrySetException(new InvalidOperationException(
            $"The server stopped while starting:{Environment.NewLine}{string.Join(Environment.NewLine, output)}"));
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try
        {
            return new LocalServer(process, await ready.Task.WaitAsync(StartTimeout));
        }
        catch
        {
            await StopAsync(process);
            throw;
        }
    }

    public async Task<StatusReply> StatusAsync() => (await Http.GetFromJsonAsync<StatusReply>(new Uri(Url, "/status")))!;

    /// <summary>The largest amount of memory that the process has had so far.</summary>
    public long PeakMemory()
    {
        _process.Refresh();
        return _process.PeakWorkingSet64;
    }

    /// <summary>Ends the process at once. It gets no chance to clean up.</summary>
    public Task KillAsync() => StopAsync(_process);

    public async ValueTask DisposeAsync() => await StopAsync(_process);

    private static async Task StopAsync(Process process)
    {
        try
        {
            process.Kill();
        }
        catch (InvalidOperationException)
        {
            return; // Already gone and cleaned up.
        }

        await process.WaitForExitAsync();
        process.Dispose();
    }
}
