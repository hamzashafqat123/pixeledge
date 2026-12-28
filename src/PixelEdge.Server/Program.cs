using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using PixelEdge.Core;
using PixelEdge.Server;

var builder = WebApplication.CreateBuilder(args);
var settings = ServerSettings.From(builder.Configuration);
var options = (builder.Configuration.GetSection("PixelEdge").Get<PixelEdgeOptions>() ?? new PixelEdgeOptions()).Validated();
var testFolder = string.IsNullOrEmpty(settings.TestFolder) ? null : new TestFolder(settings.TestFolder);

// This middleware logs a stack trace even for failures that Problems answers, so anyone could fill the log with unsigned
// URLs. Problems logs the unexpected ones itself.
builder.Logging.AddFilter("Microsoft.AspNetCore.Diagnostics.ExceptionHandlerMiddleware", LogLevel.None);
builder.WebHost.UseUrls(settings.ListenUrl);
builder.WebHost.ConfigureKestrel(kestrel =>
{
    kestrel.AddServerHeader = false;
    kestrel.Limits.MaxRequestBodySize = options.MaxUploadBytes + 1; // One more, so that our own check gives the message.
});

var services = builder.Services;
services.Configure<HostOptions>(host => host.ShutdownTimeout = TimeSpan.FromSeconds(10));
services.AddSingleton(settings);
services.AddSingleton(options);
services.AddSingleton(new UrlSigner(settings.SigningKey));
services.AddSingleton<IImageCodec>(_ => testFolder?.Watch(new VipsCodec(options)) ?? new VipsCodec(options));
services.AddSingleton(_ => new VariantStore(options, testFolder));
services.AddSingleton(_ => new WorkGate(options.MaxRenders, options.MaxQueue));
services.AddSingleton<OriginalStore>();
services.AddSingleton(provider => new VariantMaker(
    provider.GetRequiredService<VariantStore>(),
    provider.GetRequiredService<IImageCodec>(),
    provider.GetRequiredService<WorkGate>(),
    options,
    error => provider.GetRequiredService<ILogger<VariantMaker>>().LogError(error, "A variant was made but could not be stored.")));
services.AddHostedService<Sweeper>();
services.AddProblemDetails();
services.AddExceptionHandler<Problems>();
services.AddEndpointsApiExplorer();
services.AddSwaggerGen(swagger => swagger.SwaggerDoc("v1", new() { Title = "PixelEdge", Version = "v1" }));

var app = builder.Build();
app.Use((http, next) =>
{
    http.Response.OnStarting(() =>
    {
        http.Response.Headers.XContentTypeOptions = "nosniff";
        return Task.CompletedTask;
    });
    return next(http);
});
app.UseExceptionHandler(_ => { });
app.UseStatusCodePages();
app.UseSwagger();
app.UseSwaggerUI();
app.MapImages();
if (settings.Demo)
{
    await app.MapDemoAsync();
}
else
{
    app.MapGet("/", () => Results.Redirect("/swagger")).ExcludeFromDescription();
}

// Fail at the start, not at the first request, if libvips or the file locks do not work here.
_ = app.Services.GetRequiredService<VariantMaker>();
await app.StartAsync();

// With port 0 the system picks a free port. The program that started this server reads the address from this line.
var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
Console.WriteLine($"{ServerOutput.ReadyPrefix}{address}");

if (settings.StopWhenInputCloses)
{
    // The other end of this pipe closes when the parent ends, even if it crashes. This works the same on Windows and Linux.
    _ = Task.Factory.StartNew(
        () =>
        {
            while (Console.In.ReadLine() is not null)
            {
            }

            app.Lifetime.StopApplication();
        },
        TaskCreationOptions.LongRunning);
}

await app.WaitForShutdownAsync();

public static class ServerOutput
{
    public const string ReadyPrefix = "PixelEdge ready at ";
}
