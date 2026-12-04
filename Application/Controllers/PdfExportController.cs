using System;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;
using PikaNoteAPI.Infrastructure.Adapters.Http;
using PikaNoteAPI.Infrastructure.Services.Pdf;
using PikaNoteAPI.Infrastructure.Services.Security;
using PikaNoteAPI.Models;

namespace PikaNoteAPI.Application.Controllers;

public sealed class CreatePdfExportRequest
{
    public string? ConfirmationToken { get; set; }
}

public sealed class StorePdfExportRequest
{
    public bool AttachToNote { get; set; }
}

[ApiController]
[Route("/notes/{noteId:guid}/pdf-exports")]
[EnableCors("Base")]
[Authorize(Policy = "AdministratorOrModerator")]
public sealed class PdfExportController(PdfExportService exports, ICorsPolicyProvider cors,
    Microsoft.Extensions.Configuration.IConfiguration configuration, ILogger<PdfExportController> logger) : ControllerBase
{
    [HttpPost]
    [RequestSizeLimit(16384)]
    public Task<IActionResult> Create(string noteId, [FromBody] CreatePdfExportRequest request) =>
        Execute(async (token, owner) =>
        {
            var result = await exports.Create(token, owner, noteId, request.ConfirmationToken, HttpContext.RequestAborted);
            return Created($"/notes/{noteId}/pdf-exports/{result.ExportId}",
                new ApiResponse { Success = true, Payload = result });
        });

    [HttpPost("{exportId:guid}/download")]
    [RequestSizeLimit(1024)]
    public Task<IActionResult> Download(string noteId, Guid exportId) =>
        Execute(async (token, owner) =>
        {
            await exports.Download(token, owner, noteId, exportId, async (file, fileName, cancellationToken) =>
            {
                Response.ContentType = "application/pdf";
                Response.Headers.CacheControl = "no-store";
                Response.Headers.XContentTypeOptions = "nosniff";
                Response.GetTypedHeaders().ContentDisposition = new ContentDispositionHeaderValue("attachment")
                {
                    FileNameStar = fileName
                };
                // Complete the response only after deletion; do not set Content-Length.
                await file.CopyToAsync(Response.Body, 65536, cancellationToken);
                await Response.Body.FlushAsync(cancellationToken);
            }, HttpContext.RequestAborted);
            return new EmptyResult();
        });

    [HttpPost("{exportId:guid}/store")]
    [RequestSizeLimit(1024)]
    public Task<IActionResult> Store(string noteId, Guid exportId, [FromBody] StorePdfExportRequest request) =>
        Execute(async (token, owner) => Ok(new ApiResponse
        {
            Success = true,
            Payload = await exports.Store(token, owner, noteId, exportId,
                request.AttachToNote, HttpContext.RequestAborted)
        }));

    private async Task<IActionResult> Execute(Func<string, string, Task<IActionResult>> action)
    {
        Response.Headers.CacheControl = "no-store";
        var token = ValidatedUserCredential.Get(HttpContext);
        var subject = User.FindFirst("sub")?.Value ?? User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(subject))
            return Unauthorized();
        if (!await IsTrustedMutation())
            return Error(403, "untrusted_origin", "The export request origin is not allowed.");
        var owner = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            new UserTokenValidationSettings(configuration).Issuer.AbsoluteUri + "\n" + subject)));
        try
        {
            return await action(token, owner);
        }
        catch (PdfConsentRequiredException exception)
        {
            return StatusCode(409, new ApiResponse
            {
                Success = false, Message = "This PDF would expose masked values. Confirm plaintext export to continue.",
                Payload = new { code = "masked_confirmation_required", exception.ConfirmationToken }
            });
        }
        catch (PdfExportException exception)
        {
            return Error(exception.StatusCode, exception.Code, exception.Message);
        }
        catch (AttachmentRequestException exception)
        {
            return Error(exception.StatusCode, exception.Code, exception.Message);
        }
        catch (ArgumentException)
        {
            return Error(400, "invalid_export_content", "The saved note cannot be exported.");
        }
        catch (OperationCanceledException) when (HttpContext.RequestAborted.IsCancellationRequested)
        {
            return new EmptyResult();
        }
        catch (Exception exception)
        {
            logger.LogError("PDF export failed: TraceId={TraceId}, FailureType={FailureType}",
                HttpContext.TraceIdentifier, exception.GetType().Name);
            return Error(exception is System.Net.Http.HttpRequestException ? 502 : 503,
                "export_unavailable", "The PDF export could not be completed. Please retry.");
        }
    }

    private IActionResult Error(int status, string code, string message)
    {
        if (Response.HasStarted)
        {
            HttpContext.Abort();
            return new EmptyResult();
        }
        return StatusCode(status, new ApiResponse { Success = false, Message = message, Payload = new { code } });
    }

    private async Task<bool> IsTrustedMutation()
    {
        if (Startup.CountIdentityCookies(Request) == 0)
            return true;
        var origins = Request.Headers.Origin;
        string? origin = origins.Count == 1 ? origins[0] : null;
        if (origins.Count == 0 && Request.Headers.Referer.Count == 1
            && Uri.TryCreate(Request.Headers.Referer[0], UriKind.Absolute, out var referer))
            origin = referer.GetLeftPart(UriPartial.Authority);
        if (string.IsNullOrWhiteSpace(origin))
            return false;
        var policy = await cors.GetPolicyAsync(HttpContext, "Base");
        return policy?.IsOriginAllowed(origin) == true;
    }
}
