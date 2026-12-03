using System;
using System.Security.Authentication;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using PikaNoteAPI.Application.Filters;
using PikaNoteAPI.Domain.Contract;
using PikaNoteAPI.Domain.Models.DTO;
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
    public async Task<IActionResult> List(string noteId)
    {
        var token = HttpContext.Request.Cookies[".AspNet.Identity"];
        if (string.IsNullOrWhiteSpace(token))
        {
            return Unauthorized();
        }

        var attachments = await notes.GetAttachments(token, noteId);
        return attachments == null
            ? NotFound()
            : Ok(new ApiResponse { Success = true, Payload = attachments });
    }

    [HttpPost]
    public async Task<IActionResult> Add(string noteId, [FromBody] AddAttachmentDto? input)
    {
        var token = HttpContext.Request.Cookies[".AspNet.Identity"];
        if (string.IsNullOrWhiteSpace(token))
        {
            return Unauthorized();
        }

        if (input == null)
        {
            logger.LogWarning("Attachment add rejected with 400: empty payload for note {NoteId}", noteId);
            return BadRequest(new ApiResponse { Success = false, Message = "Attachment payload is required." });
        }

        try
        {
            var attachment = await notes.AddAttachment(token, noteId, input);
            return attachment == null
                ? NotFound()
                : Created($"/notes/{noteId}/attachments/{attachment.Id}",
                    new ApiResponse { Success = true, Payload = attachment });
        }
        catch (ArgumentException exception)
        {
            logger.LogWarning(
                "Attachment add rejected with 400 for note {NoteId}: {Message}",
                noteId,
                exception.Message);
            return BadRequest(new ApiResponse { Success = false, Message = exception.Message });
        }
        catch (InvalidOperationException exception)
        {
            logger.LogWarning(
                "Attachment add rejected with 400 for note {NoteId}: {Message}",
                noteId,
                exception.Message);
            return BadRequest(new ApiResponse { Success = false, Message = exception.Message });
        }
        catch (AuthenticationException)
        {
            return Unauthorized();
        }
    }

    [HttpGet("{attachmentId}/actions")]
    public async Task<IActionResult> Actions(string noteId, string attachmentId)
    {
        var token = HttpContext.Request.Cookies[".AspNet.Identity"];
        if (string.IsNullOrWhiteSpace(token))
        {
            return Unauthorized();
        }

        var attachment = await notes.GetAttachment(token, noteId, attachmentId);
        return attachment == null
            ? NotFound()
            : Ok(new ApiResponse
            {
                Success = true,
                Payload = new
                {
                    attachment.Id,
                    attachment.DownloadUrl,
                    attachment.GoToUrl
                }
            });
    }
}
