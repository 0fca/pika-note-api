using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using PikaNoteAPI.Application.Filters;
using PikaNoteAPI.Domain.Contract;
using PikaNoteAPI.Domain.Models.DTO;
using PikaNoteAPI.Infrastructure.Adapters.Http;
using PikaNoteAPI.Models;

namespace PikaNoteAPI.Application.Controllers;

[ApiController]
[Route("/notes/{noteId}/attachments")]
[Consumes("application/json")]
[EnableCors("Base")]
[PikaCoreAuthorize]
[Authorize(Policy = "AdministratorOrModerator")]
public sealed class AttachmentController(
    INotes notes,
    ILogger<AttachmentController> logger) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(string noteId, [FromQuery] bool metadataOnly = false)
    {
        var token = HttpContext.Request.Cookies[".AspNet.Identity"];
        if (string.IsNullOrWhiteSpace(token))
        {
            return Unauthorized();
        }

        try
        {
            var attachments = await notes.GetAttachments(token, noteId, metadataOnly);
            return attachments == null
                ? NotFound()
                : Ok(new ApiResponse { Success = true, Payload = attachments });
        }
        catch (AttachmentRequestException exception)
        {
            return AttachmentError(exception);
        }
    }

    [HttpPost]
    public async Task<IActionResult> Add(string noteId, [FromBody] AddAttachmentDto? input, [FromQuery] bool metadataOnly = false)
    {
        var token = HttpContext.Request.Cookies[".AspNet.Identity"];
        if (string.IsNullOrWhiteSpace(token))
        {
            return Unauthorized();
        }

        if (input == null)
        {
            logger.LogWarning("Attachment add rejected with 400: empty payload");
            return BadRequest(new ApiResponse { Success = false, Message = "Attachment payload is required." });
        }

        try
        {
            logger.LogDebug("Attachment add started: TraceId={TraceId}, MetadataOnly={MetadataOnly}", HttpContext.TraceIdentifier, metadataOnly);
            var attachment = await notes.AddAttachment(token, noteId, input, metadataOnly);
            logger.LogDebug("Attachment add completed: TraceId={TraceId}, Found={Found}", HttpContext.TraceIdentifier, attachment != null);
            return attachment == null
                ? NotFound()
                : Created($"/notes/{noteId}/attachments/{attachment.Id}",
                    new ApiResponse { Success = true, Payload = attachment });
        }
        catch (ArgumentException exception)
        {
            logger.LogWarning(
                "Attachment add rejected with 400 ({FailureType})",
                exception.GetType().Name);
            return BadRequest(new ApiResponse { Success = false, Message = exception.Message });
        }
        catch (AttachmentRequestException exception)
        {
            return AttachmentError(exception);
        }
    }

    [HttpGet("{attachmentId}/actions")]
    public async Task<IActionResult> Actions(string noteId, string attachmentId, [FromQuery] string? purpose = null)
    {
        var token = HttpContext.Request.Cookies[".AspNet.Identity"];
        if (string.IsNullOrWhiteSpace(token))
        {
            return Unauthorized();
        }

        try
        {
            var attachment = await notes.GetAttachment(token, noteId, attachmentId, purpose != "goto");
            return attachment == null
                ? NotFound()
                : Ok(new ApiResponse
                {
                    Success = true,
                    Payload = new
                    {
                        attachment.Id,
                        attachment.DownloadUrl,
                        attachment.GoToUrl,
                        attachment.Status,
                        attachment.StatusUrl
                    }
                });
        }
        catch (AttachmentRequestException exception)
        {
            return AttachmentError(exception);
        }
    }

    private IActionResult AttachmentError(AttachmentRequestException exception)
    {
        logger.LogWarning("Attachment request failed: TraceId={TraceId}, Status={StatusCode}, Code={Code}", HttpContext.TraceIdentifier, exception.StatusCode, exception.Code);
        return StatusCode(exception.StatusCode, new ApiResponse
        {
            Success = false,
            Message = exception.Message,
            Payload = new { code = exception.Code }
        });
    }
}
