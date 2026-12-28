using Microsoft.AspNetCore.Diagnostics;
using PixelEdge.Core;

namespace PixelEdge.Server;

/// <summary>Turns every expected failure into problem+json with a fitting status. ASP.NET Core adds no-store to all of them.</summary>
public sealed class Problems(IProblemDetailsService writer, ILogger<Problems> log) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext http, Exception exception, CancellationToken cancellationToken)
    {
        if (http.RequestAborted.IsCancellationRequested)
        {
            http.Response.StatusCode = StatusCodes.Status499ClientClosedRequest; // Nobody reads this, but the logs do.
            return true;
        }

        var status = exception switch
        {
            BadRequestException => 400,
            UploadKeyException => 401,
            SignatureException => 403,
            OriginalNotFoundException => 404,
            ImageRejectedException { Reason: Rejection.TooLarge } => 413,
            ImageRejectedException { Reason: Rejection.UnsupportedType } => 415,
            ImageRejectedException => 422,
            BusyException => 503,
            BadHttpRequestException bad => bad.StatusCode,
            _ => 500,
        };
        if (status == 500)
        {
            log.LogError(exception, "Request failed.");
        }
        else if (exception.InnerException is { } inner)
        {
            log.LogInformation("{Status}: {Reason}", status, inner.Message);
        }

        http.Response.StatusCode = status;
        if (status == 503)
        {
            http.Response.Headers.RetryAfter = "2";
        }

        return await writer.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = http,
            ProblemDetails = { Status = status, Detail = status == 500 ? "An unexpected error. The log of the server has the details." : exception.Message },
        });
    }
}
