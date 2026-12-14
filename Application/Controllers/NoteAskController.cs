using System;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Http;
using PikaNoteAPI.Application.Services;
using PikaNoteAPI.Infrastructure.Adapters.Http;
using PikaNoteAPI.Infrastructure.Services.NoteAsk;
using PikaNoteAPI.Infrastructure.Services.Security;

namespace PikaNoteAPI.Application.Controllers;

public sealed class NoteAskRequest
{
    [Required]
    public Guid BucketId { get; init; }
    [Required, StringLength(500, MinimumLength = 1)]
    public string Question { get; init; } = string.Empty;
}

public sealed record NoteAskError(string Code, string Message, string TraceId);

[ApiController]
[Route("/notes/ask")]
[EnableCors("Base")]
[Authorize(Policy = "AdministratorOrModerator")]
[Tags("NoteAsk")]
public sealed class NoteAskController(NoteAskService service, PdfExportRequestAuthorization origin) : ControllerBase
{
    [HttpPost]
    [ProducesResponseType(typeof(NoteAskResponse), 200)]
    [ProducesResponseType(typeof(NoteAskError), 400)]
    [ProducesResponseType(typeof(NoteAskError), 401)]
    [ProducesResponseType(typeof(NoteAskError), 403)]
    [ProducesResponseType(typeof(NoteAskError), 413)]
    [ProducesResponseType(typeof(NoteAskError), 429)]
    [ProducesResponseType(typeof(NoteAskError), 502)]
    [ProducesResponseType(typeof(NoteAskError), 503)]
    [ProducesResponseType(typeof(NoteAskError), 504)]
    public Task<IActionResult> Ask() => ReadRequest(false);

    [HttpPost("evidence")]
    [ApiExplorerSettings(IgnoreApi = true)]
    public Task<IActionResult> Evidence() => ReadRequest(true);

    private async Task<IActionResult> ReadRequest(bool evidenceOnly)
    {
        var token = ValidatedUserCredential.Get(HttpContext);
        if (string.IsNullOrEmpty(token))
            throw new NoteAskException(401, "NOTE_ASK_AUTHENTICATION", "Valid credentials are required.");
        if (!await origin.IsTrustedMutation(HttpContext))
            throw new NoteAskException(403, "NOTE_ASK_ORIGIN", "The request origin is not allowed.");
        if (Request.ContentType?.Split(';')[0].Trim().Equals("application/json", StringComparison.OrdinalIgnoreCase) != true)
            throw new NoteAskException(400, "NOTE_ASK_INVALID_REQUEST", "A JSON request is required.");
        if (Request.ContentLength > 8192)
            throw new NoteAskException(413, "NOTE_ASK_TOO_LARGE", "The request exceeds the supported limit.");
        JsonDocument json;
        try { json = await BoundedJson.Read(Request.Body, 8192, HttpContext.RequestAborted); }
        catch (NoteAskException exception) when (exception.Status == 502)
        {
            throw new NoteAskException(400, "NOTE_ASK_INVALID_REQUEST", "The request is invalid.");
        }
        using (json)
        {
            var root = json.RootElement;
            if (!BoundedJson.HasExactProperties(root, "bucketId", "question")
                || root.GetProperty("bucketId").ValueKind != JsonValueKind.String
                || !root.GetProperty("bucketId").TryGetGuid(out var bucketId) || bucketId == Guid.Empty
                || root.GetProperty("question").ValueKind != JsonValueKind.String)
                throw new NoteAskException(400, "NOTE_ASK_INVALID_REQUEST", "A valid selected bucket and question are required.");
            var question = root.GetProperty("question").GetString()!.Trim();
            if (question.Length is < 1 or > 500 || string.IsNullOrWhiteSpace(question.Trim('*'))
                || question.IndexOf('\0') >= 0)
                throw new NoteAskException(400, "NOTE_ASK_INVALID_REQUEST", "The question must contain 1 to 500 characters.");
            if (evidenceOnly)
                return Ok(await service.RetrieveEvidence(token, bucketId, question, HttpContext.RequestAborted));
            return Ok(await service.Ask(token, bucketId, question, Request.Headers.AcceptLanguage.ToString(),
                HttpContext.TraceIdentifier, HttpContext.RequestAborted));
        }
    }
}
