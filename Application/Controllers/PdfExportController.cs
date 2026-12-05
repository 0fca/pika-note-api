using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Mvc;
using PikaNoteAPI.Application.Services;
using PikaNoteAPI.Domain.Models.DTO;

namespace PikaNoteAPI.Application.Controllers;

[ApiController]
[Route("/notes/{noteId:guid}/pdf-exports")]
[EnableCors("Base")]
[Authorize(Policy = "AdministratorOrModerator")]
public sealed class PdfExportController(PdfExportOperations operations) : ControllerBase
{
    [HttpPost]
    [RequestSizeLimit(16384)]
    public Task<IActionResult> Create(string noteId, [FromBody] CreatePdfExportRequest request) =>
        operations.Create(HttpContext, noteId, request.ConfirmationToken);

    [HttpPost("{exportId:guid}/download")]
    [RequestSizeLimit(1024)]
    public Task<IActionResult> Download(string noteId, Guid exportId) =>
        operations.Download(HttpContext, noteId, exportId);

    [HttpPost("{exportId:guid}/store")]
    [RequestSizeLimit(1024)]
    public Task<IActionResult> Store(string noteId, Guid exportId, [FromBody] StorePdfExportRequest request) =>
        operations.Store(HttpContext, noteId, exportId, request.AttachToNote);
}
