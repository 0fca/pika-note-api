using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace PikaNoteAPI.Application.Services;

internal static class PdfDownloadResponse
{
    internal static async Task Transfer(HttpResponse response, Stream file, string fileName,
        CancellationToken cancellationToken)
    {
        response.ContentType = "application/pdf";
        response.Headers.CacheControl = "no-store";
        response.Headers.XContentTypeOptions = "nosniff";
        response.GetTypedHeaders().ContentDisposition = new ContentDispositionHeaderValue("attachment")
        {
            FileNameStar = fileName
        };
        // Complete the response only after deletion; do not set Content-Length.
        await file.CopyToAsync(response.Body, 65536, cancellationToken);
        await response.Body.FlushAsync(cancellationToken);
    }
}
