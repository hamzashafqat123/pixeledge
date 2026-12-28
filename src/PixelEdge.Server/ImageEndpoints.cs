using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Net.Http.Headers;
using PixelEdge.Core;

namespace PixelEdge.Server;

public sealed record UploadReply(string Id, int Width, int Height, string Type, string Example);

public sealed record StatusReply(string Node, int ProcessId, MakerStats Stats);

public static class ImageEndpoints
{
    public const string NodeHeader = "X-PixelEdge-Node";
    public const string ViaHeader = "X-PixelEdge-Via";
    public const string VariantHeader = "X-PixelEdge-Variant";
    private const string ForEver = "public, max-age=31536000, immutable";

    public static void MapImages(this WebApplication app)
    {
        app.MapMethods("/i/{id}", [HttpMethods.Get, HttpMethods.Head], GetAsync)
            .WithSummary("An image in the size and format that the signed query asks for: w, h, fit, q, fmt, dpr, sig.")
            .Produces(200, contentType: "image/webp").Produces(206).Produces(304)
            .ProducesProblem(400).ProducesProblem(403).ProducesProblem(404).ProducesProblem(503);
        app.MapPost("/originals", UploadAsync)
            .WithSummary("Upload a JPEG, PNG or WebP file as the request body. Needs the upload key as a bearer token.")
            .Produces<UploadReply>(201).Produces<UploadReply>(200)
            .ProducesProblem(401).ProducesProblem(413).ProducesProblem(415).ProducesProblem(422).ProducesProblem(503);
        app.MapGet("/status", (ServerSettings settings, VariantMaker maker) => new StatusReply(settings.Name, Environment.ProcessId, maker.Stats))
            .WithSummary("Counters of this process.");
        app.MapGet("/health", () => "ok").WithSummary("The process is up.");
    }

    private static async Task<FileStreamHttpResult> GetAsync(
        string id, HttpContext http, UrlSigner signer, OriginalStore originals, VariantMaker maker, ServerSettings settings)
    {
        var headers = http.Response.Headers;
        headers[NodeHeader] = settings.Name;
        var query = http.Request.Query;
        var parameters = query.Where(p => p.Key != UrlSigner.Parameter)
            .SelectMany(p => p.Value.Select(value => KeyValuePair.Create(p.Key, value ?? ""))).ToList();

        // The signature comes first. Without it, nothing is read from the disk.
        if (query[UrlSigner.Parameter] is not [{ } signature] || !signer.IsValid(id, parameters, signature))
        {
            throw new SignatureException();
        }

        var request = ImageRequest.Parse(parameters);
        if (request.Format is null)
        {
            headers.Vary = HeaderNames.Accept; // Also on a 304. Errors are not cached at all.
        }

        var original = await originals.FindAsync(id, http.RequestAborted);
        var variant = Variant.Resolve(request, original, Negotiation.Choose(http.Request.Headers.Accept, original.Facts.HasAlpha));
        var (image, via) = await maker.GetAsync(original, variant, http.RequestAborted);

        headers[ViaHeader] = via.ToString().ToLowerInvariant();
        headers[VariantHeader] = variant.FileName;
        headers["Cross-Origin-Resource-Policy"] = "cross-origin"; // Images are there to be shown on other sites.
        http.Response.OnStarting(() =>
        {
            // The URL names the bytes it was made from, so its picture never changes. A 416 is an error and is not kept.
            headers.CacheControl = http.Response.StatusCode is 200 or 206 or 304 ? ForEver : "no-store";
            return Task.CompletedTask;
        });

        // ASP.NET Core does HEAD, If-None-Match, Range and If-Range, and closes the stream.
        return TypedResults.File(
            image.Content, Variant.ContentType(variant.Format), entityTag: new EntityTagHeaderValue($"\"{image.Tag}\""), enableRangeProcessing: true);
    }

    private static async Task<IResult> UploadAsync(HttpContext http, OriginalStore originals, UrlSigner signer, ServerSettings settings)
    {
        if (!HasUploadKey(http.Request.Headers.Authorization, settings.UploadKey))
        {
            http.Response.Headers.WWWAuthenticate = "Bearer";
            throw new UploadKeyException();
        }

        var (original, created) = await originals.AddAsync(http.Request.Body, http.Request.ContentType, http.RequestAborted);
        var reply = new UploadReply(
            original.Id, original.Facts.Width, original.Facts.Height, Variant.ContentType(original.Facts.Format), signer.PathFor(original.Id, ("w", "640")));
        return created ? TypedResults.Created(reply.Example, reply) : TypedResults.Ok(reply);
    }

    private static bool HasUploadKey(string? authorization, string key)
    {
        const string scheme = "Bearer ";
        return authorization is not null
            && authorization.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)
            && CryptographicOperations.FixedTimeEquals(
                SHA256.HashData(Encoding.UTF8.GetBytes(authorization[scheme.Length..])), SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    }
}

public sealed class SignatureException() : Exception("The URL has no valid signature.");

public sealed class UploadKeyException() : Exception("The upload key is missing or wrong.");
