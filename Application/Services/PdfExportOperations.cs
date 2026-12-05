using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using PikaNoteAPI.Infrastructure.Adapters.Http;
using PikaNoteAPI.Infrastructure.Services.Pdf;
using PikaNoteAPI.Models;

namespace PikaNoteAPI.Application.Services;

public sealed class PdfExportOperations(PdfExportService exports, PdfExportRequestAuthorization authorization,
    ILogger<PdfExportOperations> logger)
{
    public Task<IActionResult> Create(HttpContext context, string noteId, string? confirmationToken) =>
        Execute(context, async caller =>
        {
            var result = await exports.Create(caller.Token, caller.Owner, noteId, confirmationToken, context.RequestAborted);
            return new CreatedResult($"/notes/{noteId}/pdf-exports/{result.ExportId}",
                new ApiResponse { Success = true, Payload = result });
        });

    public Task<IActionResult> Download(HttpContext context, string noteId, Guid exportId) =>
        Execute(context, async caller =>
        {
            await exports.Download(caller.Token, caller.Owner, noteId, exportId,
                (file, fileName, cancellationToken) =>
                    PdfDownloadResponse.Transfer(context.Response, file, fileName, cancellationToken),
                context.RequestAborted);
            return new EmptyResult();
        });

    public Task<IActionResult> Store(HttpContext context, string noteId, Guid exportId, bool attachToNote) =>
        Execute(context, async caller => new OkObjectResult(new ApiResponse
        {
            Success = true,
            Payload = await exports.Store(caller.Token, caller.Owner, noteId, exportId, attachToNote, context.RequestAborted)
        }));

    private async Task<IActionResult> Execute(HttpContext context, Func<PdfExportCaller, Task<IActionResult>> action)
    {
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            var caller = await authorization.Authorize(context);
            return caller == null ? new UnauthorizedResult() : await action(caller);
        }
        catch (PdfConsentRequiredException exception)
        {
            return new ObjectResult(new ApiResponse
            {
                Success = false, Message = "This PDF would expose masked values. Confirm plaintext export to continue.",
                Payload = new { code = "masked_confirmation_required", exception.ConfirmationToken }
            }) { StatusCode = 409 };
        }
        catch (PdfExportException exception)
        {
            return Error(context, exception.StatusCode, exception.Code, exception.Message);
        }
        catch (AttachmentRequestException exception)
        {
            return Error(context, exception.StatusCode, exception.Code, exception.Message);
        }
        catch (ArgumentException)
        {
            return Error(context, 400, "invalid_export_content", "The saved note cannot be exported.");
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            return new EmptyResult();
        }
        catch (Exception exception)
        {
            logger.LogError("PDF export failed: TraceId={TraceId}, FailureType={FailureType}",
                context.TraceIdentifier, exception.GetType().Name);
            return Error(context, exception is System.Net.Http.HttpRequestException ? 502 : 503,
                "export_unavailable", "The PDF export could not be completed. Please retry.");
        }
    }

    private static IActionResult Error(HttpContext context, int status, string code, string message)
    {
        if (context.Response.HasStarted)
        {
            context.Abort();
            return new EmptyResult();
        }
        return new ObjectResult(new ApiResponse { Success = false, Message = message, Payload = new { code } })
        {
            StatusCode = status
        };
    }
}
